using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace ZavaDiscoveryCoach.Runtime;

/// <summary>Owned configuration copies with immutable weight links; never changes a shared model's search settings.</summary>
public static class BoundedModelCache
{
    private const string Owner = ".zava-context-cache.json";
    private const string Shared = ".zava-immutable-weights.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string ModelDirectory(string cache, string modelId)
    {
        if (!Regex.IsMatch(modelId, @"^[A-Za-z0-9._-]+:[0-9]+$"))
            throw new ArgumentException("Only a versioned catalog model ID is accepted.");
        return Path.Combine(Path.GetFullPath(cache), "Microsoft", modelId.Replace(':', '-'));
    }

    public static string Prepare(string source, string destination, IEnumerable<string> modelIds, int contextLimit)
    {
        if (!DevicePlans.Profiles.Any(p => p.ContextLimitTokens == contextLimit)) throw new ArgumentOutOfRangeException(nameof(contextLimit));
        source = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
        destination = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar);
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase))
        {
            CheckOwnedPath(destination);
            string existing = Path.Combine(destination, Owner);
            if (!File.Exists(existing) || JsonNode.Parse(File.ReadAllText(existing))?["context_limit"]?.GetValue<int>() != contextLimit)
                throw new InvalidOperationException("The selected cache is not an owned view for this context limit.");
            return destination;
        }
        if (destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The owned view must be separate from, not above/below, the source cache.");
        CheckOwnedPath(destination);
        string marker = Path.Combine(destination, Owner);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any() && !File.Exists(marker))
            throw new InvalidOperationException("Refusing to reuse a nonempty cache that this application does not own.");
        Directory.CreateDirectory(destination);
        using var gate = new FileStream(Path.Combine(destination, ".zava-context.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(marker))
        {
            var previous = JsonNode.Parse(File.ReadAllText(marker));
            if (previous?["context_limit"]?.GetValue<int>() != contextLimit)
                throw new InvalidOperationException("A context view cannot be repurposed for another context limit.");
        }
        else
            File.WriteAllText(marker, JsonSerializer.Serialize(new
            {
                schema = 1, context_limit = contextLimit, source_cache = source,
                note = "Configurations are owned copies. Weight hardlinks must never be overwritten, downloaded over, or assigned attributes."
            }, Json));
        foreach (string catalog in new[] { "foundry.modelinfo.json", "foundry.local.modelinfo.json" })
        {
            string input = Path.Combine(source, catalog), output = Path.Combine(destination, catalog);
            if (!File.Exists(input) || File.Exists(output)) continue;
            string text = File.ReadAllText(input);
            using var parsed = JsonDocument.Parse(text);
            File.WriteAllText(output, text);
        }
        foreach (string id in modelIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string input = ModelDirectory(source, id), output = ModelDirectory(destination, id);
            if (!Directory.Exists(input)) continue;
            Directory.CreateDirectory(output);
            // Write the guard before the first link, so even an interrupted preparation cannot permit a later download over shared weights.
            File.WriteAllText(Path.Combine(output, Shared), JsonSerializer.Serialize(new { source = input, immutable = true }, Json));
            foreach (string file in Directory.EnumerateFiles(input, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".zava-", StringComparison.Ordinal))
                    continue;
                string target = Path.Combine(output, Path.GetRelativePath(input, file));
                CheckOwnedPath(target);
                if (File.Exists(target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (IsWeight(name))
                {
                    if (!CreateHardLink(target, file, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error(),
                            "Immutable weight linking failed. Source and owned cache must be on the same local NTFS volume; no full-weight copy fallback is attempted.");
                }
                else File.Copy(file, target);
            }
            if (!id.StartsWith("openai-whisper-", StringComparison.OrdinalIgnoreCase))
                ApplyLimit(output, contextLimit, required: false);
        }
        return destination;
    }

    public static bool HasSharedWeights(string cache, string modelId) =>
        File.Exists(Path.Combine(ModelDirectory(cache, modelId), Shared));

    public static int ApplyLimit(string directory, int contextLimit, bool required)
    {
        if (!DevicePlans.Profiles.Any(p => p.ContextLimitTokens == contextLimit)) throw new ArgumentOutOfRangeException(nameof(contextLimit));
        bool owned = false;
        for (string? item = Path.GetFullPath(directory); item is not null; item = Path.GetDirectoryName(item))
            if (File.Exists(Path.Combine(item, Owner))) { owned = true; break; }
        if (!owned) throw new InvalidOperationException("Generation settings may only be changed inside a marked application-owned context view.");
        int found = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "genai_config.json", SearchOption.AllDirectories))
        {
            CheckOwnedPath(path);
            JsonObject config = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ??
                throw new InvalidDataException("Invalid generation configuration.");
            JsonObject search = config["search"] as JsonObject ?? new JsonObject();
            int previous = search["max_length"]?.GetValue<int>() ?? contextLimit;
            if (previous < 1) throw new InvalidDataException("Generation max_length must be positive.");
            if (previous < contextLimit) throw new InvalidDataException("The selected configuration does not permit extending its original search limit.");
            JsonObject? model = config["model"] as JsonObject;
            int? structural = model?["context_length"]?.GetValue<int>();
            if (structural < contextLimit)
                throw new InvalidDataException("The selected model's structural context is below the requested bound.");
            if (required && structural is null)
                throw new InvalidDataException("The owned configuration has no structural model.context_length; KV allocation cannot be bounded safely.");
            int bounded = contextLimit;
            if (search["max_length"] is null || previous != bounded || structural != contextLimit)
            {
                search["max_length"] = bounded;
                config["search"] = search;
                // ORT allocates the KV cache from model.context_length, not search.max_length.
                if (model is not null && structural is not null) model["context_length"] = contextLimit;
                string next = path + ".zava-new";
                File.WriteAllText(next, config.ToJsonString(Json));
                File.Move(next, path, true);
            }
            found++;
        }
        if (required && found == 0)
            throw new InvalidOperationException("No owned genai_config.json was found; an output-token cap is not a KV/context bound. Live reasoning is blocked.");
        return found;
    }

    public static IReadOnlyList<ContextConfiguration> Inspect(string directory) =>
        Directory.EnumerateFiles(directory, "genai_config.json", SearchOption.AllDirectories).Select(path =>
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var json = JsonDocument.Parse(bytes);
            int? structural = json.RootElement.TryGetProperty("model", out var model) &&
                model.TryGetProperty("context_length", out var context) ? context.GetInt32() : null;
            return new ContextConfiguration(path, json.RootElement.GetProperty("search").GetProperty("max_length").GetInt32(),
                Convert.ToHexStringLower(SHA256.HashData(bytes)), structural);
        }).ToArray();

    private static bool IsWeight(string name) =>
        name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".onnx.data", StringComparison.OrdinalIgnoreCase) ||
        new[] { ".bin", ".safetensors", ".gguf", ".model" }.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    private static void CheckOwnedPath(string path)
    {
        for (string? item = Path.GetFullPath(path); item is not null; item = Path.GetDirectoryName(item))
            if ((Directory.Exists(item) || File.Exists(item)) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Owned cache/configuration paths cannot be junctions or symbolic links.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);
}
