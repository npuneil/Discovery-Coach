using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using ZavaDiscoveryCoach.Crm;
using ZavaDiscoveryCoach.Runtime;

namespace ZavaDiscoveryCoach;

internal static class Headless
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args)
    {
        var live = args.Contains("--live-test", StringComparer.OrdinalIgnoreCase);
        var replay = args.Contains("--replay", StringComparer.OrdinalIgnoreCase);
        string output;
        try { output = Path.GetFullPath(ReportDestination(args) ?? Path.Combine(".runtime", live ? "coach-live-test.json" : replay ? "coach-replay.json" : "coach-diagnostics.json")); }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 1; }
        var results = new List<CoachTurnResult>();
        HardwareInfo? hardware = null;
        RuntimeState? state = null;
        CoachRuntime? activeRuntime = null;
        IReadOnlyList<DeviceProfile> profiles = [];
        IReadOnlyList<CoachScenario> scenarios = [];
        var stopwatch = Stopwatch.StartNew();
        long peakPrivate = 0, peakWorkingSet = 0;
        string? failure = null;
        string? profileId = null;
        CrmView? crm = null;
        var exitCode = 0;
        using var sampleLifetime = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            using var process = Process.GetCurrentProcess();
            try
            {
                while (!sampleLifetime.IsCancellationRequested)
                {
                    process.Refresh();
                    Interlocked.Exchange(ref peakPrivate, Math.Max(Interlocked.Read(ref peakPrivate), process.PrivateMemorySize64));
                    Interlocked.Exchange(ref peakWorkingSet, Math.Max(Interlocked.Read(ref peakWorkingSet), process.PeakWorkingSet64));
                    await Task.Delay(100, sampleLifetime.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            var options = ParseOptions(args);
            if (new[] { "--live-test", "--replay", "--list-profiles", "--diagnostics" }.Count(options.ContainsKey) != 1)
                throw new ArgumentException("Choose one execution mode.");
            var crmMode = options.GetValueOrDefault("--crm") ?? "none";
            if (crmMode is not ("none" or "mock")) throw new ArgumentException("--crm accepts only none or mock. No external tenant is supported.");
            if (!live && !replay && crmMode != "none") throw new ArgumentException("Diagnostics never call MCP.");
            if (!live && options.ContainsKey("--prepare")) throw new ArgumentException("--prepare requires --live-test.");
            bool parallel = options.ContainsKey("--parallel"), sequentialFlag = options.ContainsKey("--sequential");
            bool captionsOn = options.ContainsKey("--captions"), captionsOff = options.ContainsKey("--no-captions");
            if (parallel && sequentialFlag || captionsOn && captionsOff) throw new ArgumentException("Conflicting residency or caption flags.");
            await using var runtime = new CoachRuntime(DataDirectory(), options.GetValueOrDefault("--state-dir")) { Rehearsal = !live };
            activeRuntime = runtime;
            hardware = await runtime.DetectHardwareAsync();
            profiles = runtime.Profiles; scenarios = runtime.Scenarios;
            profileId = options.GetValueOrDefault("--profile");
            if (live || replay)
            {
                if (profileId is null) throw new ArgumentException("Execution requires an explicit --profile ID.");
                var profile = profiles.SingleOrDefault(p => p.Id == profileId) ?? throw new ArgumentException("Unknown --profile ID.");
                var scenarioId = options.GetValueOrDefault("--scenario") ?? "owner-home-move";
                var script = runtime.GetScript(scenarioId);
                var turns = int.Parse(options.GetValueOrDefault("--turns") ?? "2", System.Globalization.CultureInfo.InvariantCulture);
                if (turns < 1 || turns > script.Turns.Count) throw new ArgumentException("--turns must fit the selected synthetic script.");
                bool sequential = sequentialFlag || (!parallel && profile.SequentialRecommended);
                bool captions = captionsOn || (!captionsOff && profile.CaptionsDefault);
                state = await runtime.LoadAsync(new LoadOptions { ProfileId = profileId,
                    Prepare = options.ContainsKey("--prepare"),
                    Sequential = sequential,
                    ReasoningModelId = options.GetValueOrDefault("--reasoning-model"), SpeechModelId = options.GetValueOrDefault("--speech-model"),
                    ModelCachePath = options.GetValueOrDefault("--model-cache"), AppDataPath = options.GetValueOrDefault("--app-data") });
                if (!state.Ready || state.Error is not null) throw new InvalidOperationException(state.Error ?? state.Note);
                crm = await RelationshipLookup.ReadAsync(crmMode == "mock", scenarioId, CancellationToken.None);
                for (var index = 0; index < turns; index++)
                    results.Add(await runtime.ProcessTurnAsync(scenarioId, index, captions, sequential));
                state = runtime.State;
            }
            else
            {
                if (profileId is not null && !profiles.Any(profile => profile.Id == profileId)) throw new ArgumentException("Unknown --profile ID.");
                state = runtime.State;
            }
        }
        catch (LookupFailure e) { state = activeRuntime?.State ?? state; crm = e.View; failure = e.Message; exitCode = 1; }
        catch (Exception e) { state = activeRuntime?.State ?? state; failure = e.Message; exitCode = 1; }
        finally
        {
            sampleLifetime.Cancel();
            await sampler;
            stopwatch.Stop();
        }
        var result = new
        {
            app_id = Program.AppId, process_id = Environment.ProcessId, schema_version = 2, mode = live ? "live-test" : replay ? "authored-replay" : "diagnostics-only",
            inference_requested = live, authored_fallback_allowed = false,
            actual_hardware = hardware, selected_profile_id = profileId,
            process_architecture = RuntimeInformation.ProcessArchitecture.ToString(), os_architecture = RuntimeInformation.OSArchitecture.ToString(),
            profile_scope = "Target configuration, not hardware emulation or measured performance for another device.",
            profiles, model_options = DevicePlans.Models, scenarios, runtime_state = state, turns = results, crm,
            live_capacity_checks = hardware is null ? null : profiles.Select(p => new
                { profile = p.Id, mismatch = DevicePlans.Incompatibility(p, hardware), partitioned_cuda = DevicePlans.UsesPartitionedCapacity(p, hardware) }),
            memory = new { process_peak_working_set_bytes = peakWorkingSet, sampled_peak_private_bytes = peakPrivate,
                private_sampling_interval_ms = 100, scope = "This process only. Host/process RAM, not VRAM or total system memory." },
            elapsed_ms = stopwatch.Elapsed.TotalMilliseconds,
            context_memory_proof = "Only app-owned model configuration and measured memory can establish a context cap. Output-token limits and request options alone are not proof. Inspect runtime_state.note.",
            consent_boundary = "Deterministic source checks and separate human confirmation only. Models are not consent authorities. No referral is submitted.",
            error = failure,
        };
        var json = JsonSerializer.Serialize(result, Json);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(output, json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not write the report: " + e.Message);
            return 1;
        }
        Console.WriteLine(json);
        return exitCode;
    }

    private static string? ReportDestination(string[] args)
    {
        var matches = args.Index().Where(a => string.Equals(a.Item, "--output", StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => RequiredValue(args, matches[0].Index),
            _ => throw new ArgumentException("Repeated --output; no report was written.")
        };
    }

    private static string RequiredValue(string[] args, int index) =>
        index + 1 < args.Length && !string.IsNullOrWhiteSpace(args[index + 1]) && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1] : throw new ArgumentException($"Missing value for {args[index]}.");

    private static Dictionary<string, string?> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            bool needsValue = name.ToLowerInvariant() switch
            {
                "--profile" or "--scenario" or "--turns" or "--crm" or "--reasoning-model" or "--speech-model" or
                "--model-cache" or "--app-data" or "--state-dir" or "--output" => true,
                "--live-test" or "--replay" or "--list-profiles" or "--diagnostics" or "--parallel" or "--sequential" or
                "--captions" or "--no-captions" or "--prepare" => false,
                _ => throw new ArgumentException($"Unknown headless option: {name}.")
            };
            if (!options.TryAdd(name, needsValue ? RequiredValue(args, i) : null))
                throw new ArgumentException($"Repeated option: {name}. No implicit first or last value is selected.");
            if (needsValue) i++;
        }
        return options;
    }

    private static string DataDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "data", "call");
            if (File.Exists(Path.Combine(path, "script.json"))) return path;
        }
        throw new DirectoryNotFoundException("Keep the independent data\\call sample pack beside the app or in its project root.");
    }
}
