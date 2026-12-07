using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZavaDiscoveryCoach.Runtime;

internal static class CudaSupplement
{
    private const string Tag = "cudnn-9.26.1.1_nvrtc-13.4.92";
    private sealed record Wheel(string Name, string Version, string File, string Sha256, string Prefix);
    private static readonly Wheel[] Wheels =
    [
        new("nvidia-cudnn-cu13", "9.26.1.1", "nvidia_cudnn_cu13-9.26.1.1-py3-none-win_arm64.whl",
            "f1f2ec54a923ca02c9d8aee02a168da87067fae9ac0a408bb9ccf4936fe4a9f7", "nvidia/cudnn/bin/"),
        new("nvidia-cuda-nvrtc", "13.4.92", "nvidia_cuda_nvrtc-13.4.92-py3-none-win_arm64.whl",
            "1620066e967e93119d67338628935cbb1196b53a1474b07f14b7b77aba477284", "nvidia/cu13/bin/arm64/")
    ];
    private static readonly string[] Libraries =
    [
        "nvrtc64_130_0.dll", "nvrtc-builtins64_134.dll", "cudnn64_9.dll", "cudnn_graph64_9.dll",
        "cudnn_engines_tensor_ir64_9.dll", "cudnn_engines_precompiled64_9.dll",
        "cudnn_engines_runtime_compiled64_9.dll", "cudnn_heuristic64_9.dll", "cudnn_ops64_9.dll",
        "cudnn_cnn64_9.dll", "cudnn_adv64_9.dll", "cudnn_ext64_9.dll"
    ];
    private static readonly object Gate = new();
    private static readonly List<nint> Handles = [];
    private static string? _loaded;

    internal static async Task EnsureAsync(string appData, bool prepare, CancellationToken token)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new InvalidOperationException("This pinned CUDA supplement is verified only for native Windows ARM64; no x64/CPU substitution is performed.");
        string target = Path.Combine(appData, "gpu-media-runtime", Tag);
        if (Directory.Exists(target) && new DirectoryInfo(target).LinkTarget is not null)
            throw new InvalidOperationException("The owned CUDA supplement must not be a junction.");
        if (!Installed(target))
        {
            if (!prepare)
                throw new InvalidOperationException("Pinned NVIDIA cuDNN/NVRTC dependencies are not prepared. Explicit Prepare is required; no silent download or fallback.");
            if (Directory.Exists(target))
                throw new InvalidDataException("An incomplete CUDA supplement already exists. Move it aside before preparing; existing files will not be deleted.");
            string parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            string staging = Path.Combine(parent, ".stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(staging, "bin"));
            Directory.CreateDirectory(Path.Combine(staging, "licenses"));
            try
            {
                await DownloadAsync(staging, token).ConfigureAwait(false);
                if (!Installed(staging)) throw new InvalidDataException("Pinned CUDA supplement or licenses are incomplete.");
                Directory.Move(staging, target);
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        }
        token.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (_loaded == target) return;
            if (_loaded is not null)
                throw new InvalidOperationException("A different CUDA supplement is already loaded in this process; restart before changing its location.");
            nint cookie = AddDllDirectory(Path.Combine(target, "bin"));
            if (cookie == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            Handles.Add(cookie);
            // NVRTC, then cuDNN core/graph/engines, before Foundry Local loads its native provider.
            foreach (string library in Libraries)
            {
                nint handle = LoadLibraryEx(Path.Combine(target, "bin", library), IntPtr.Zero, 0x100 | 0x1000);
                if (handle == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to preload pinned NVIDIA dependency " + library);
                Handles.Add(handle);
            }
            _loaded = target;
        }
    }

    private static bool Installed(string root)
    {
        try
        {
            if (!Libraries.All(name => File.Exists(Path.Combine(root, "bin", name))) ||
                !Directory.Exists(Path.Combine(root, "licenses")) ||
                !Directory.EnumerateFiles(Path.Combine(root, "licenses")).Any()) return false;
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "manifest.json")));
            return manifest?["wheels"] is JsonArray wheels && Wheels.All(expected => wheels.Any(item =>
                item?["file"]?.GetValue<string>() == expected.File &&
                item?["sha256"]?.GetValue<string>() == expected.Sha256));
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static async Task DownloadAsync(string target, CancellationToken token)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        foreach (var wheel in Wheels)
        {
            string metadata = await http.GetStringAsync($"https://pypi.org/pypi/{wheel.Name}/{wheel.Version}/json", token).ConfigureAwait(false);
            var root = JsonNode.Parse(metadata);
            string? url = (root?["urls"] as JsonArray)?.FirstOrDefault(item =>
                item?["filename"]?.GetValue<string>() == wheel.File)?["url"]?.GetValue<string>();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "files.pythonhosted.org")
                throw new InvalidDataException("The exact pinned NVIDIA wheel is unavailable from the expected HTTPS distribution host.");
            string download = Path.Combine(target, wheel.File);
            using (var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var output = File.Create(download);
                await response.Content.CopyToAsync(output, token).ConfigureAwait(false);
            }
            if (Hash(download) != wheel.Sha256) throw new InvalidDataException("NVIDIA wheel SHA-256 mismatch; nothing was installed.");
            using (var archive = ZipFile.OpenRead(download))
            {
                foreach (var entry in archive.Entries)
                {
                    string name = entry.FullName[(entry.FullName.LastIndexOf('/') + 1)..];
                    if (entry.FullName.StartsWith(wheel.Prefix, StringComparison.Ordinal) &&
                        Libraries.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                        !entry.FullName[wheel.Prefix.Length..].Contains('/'))
                        entry.ExtractToFile(Path.Combine(target, "bin", name));
                    else if (entry.FullName.EndsWith(".dist-info/licenses/LICENSE", StringComparison.Ordinal))
                        entry.ExtractToFile(Path.Combine(target, "licenses", wheel.Name + "-LICENSE.txt"));
                }
            }
            File.Delete(download);
        }
        File.WriteAllText(Path.Combine(target, "manifest.json"), JsonSerializer.Serialize(new
        {
            tag = Tag,
            wheels = Wheels.Select(w => new { name = w.Name, version = w.Version, file = w.File, sha256 = w.Sha256 }),
            note = "Pinned NVIDIA CUDA dependencies; licenses included. Explicit preparation only."
        }));
    }

    [DllImport("kernel32.dll", EntryPoint = "AddDllDirectory", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AddDllDirectory(string path);
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryEx(string path, nint file, uint flags);
}
