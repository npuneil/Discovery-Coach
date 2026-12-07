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
        try { output = Path.GetFullPath(Value(args, "--output") ?? Path.Combine(".runtime", live ? "coach-live-test.json" : replay ? "coach-replay.json" : "coach-diagnostics.json")); }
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
            await using var runtime = new CoachRuntime(DataDirectory(), Value(args, "--state-dir")) { Rehearsal = !live };
            activeRuntime = runtime;
            hardware = await runtime.DetectHardwareAsync();
            profiles = runtime.Profiles; scenarios = runtime.Scenarios;
            profileId = Value(args, "--profile");
            var crmMode = Value(args, "--crm") ?? "none";
            if (crmMode is not ("none" or "mock")) throw new ArgumentException("--crm accepts only none or mock. No external tenant is supported.");
            bool diagnostic = args.Contains("--list-profiles", StringComparer.OrdinalIgnoreCase) || args.Contains("--diagnostics", StringComparer.OrdinalIgnoreCase);
            if (((live || replay) && diagnostic) || (live && replay))
                throw new ArgumentException("Choose one execution mode.");
            if (live || replay)
            {
                if (live && (args.Contains("--rehearsal", StringComparer.OrdinalIgnoreCase) || args.Contains("--smoke", StringComparer.OrdinalIgnoreCase)))
                    throw new ArgumentException("--live-test cannot be combined with --rehearsal or --smoke. No inference was started.");
                if (profileId is null) throw new ArgumentException("Execution requires an explicit --profile ID.");
                var profile = profiles.SingleOrDefault(p => p.Id == profileId) ?? throw new ArgumentException("Unknown --profile ID.");
                var scenarioId = Value(args, "--scenario") ?? "owner-home-move";
                var script = runtime.GetScript(scenarioId);
                var turns = int.Parse(Value(args, "--turns") ?? "2", System.Globalization.CultureInfo.InvariantCulture);
                if (turns < 1 || turns > script.Turns.Count) throw new ArgumentException("--turns must fit the selected synthetic script.");
                bool parallel = args.Contains("--parallel", StringComparer.OrdinalIgnoreCase), sequentialFlag = args.Contains("--sequential", StringComparer.OrdinalIgnoreCase);
                bool captionsOn = args.Contains("--captions", StringComparer.OrdinalIgnoreCase), captionsOff = args.Contains("--no-captions", StringComparer.OrdinalIgnoreCase);
                if (parallel && sequentialFlag || captionsOn && captionsOff) throw new ArgumentException("Conflicting residency or caption flags.");
                bool sequential = sequentialFlag || (!parallel && profile.SequentialRecommended);
                bool captions = captionsOn || (!captionsOff && profile.CaptionsDefault);
                state = await runtime.LoadAsync(new LoadOptions { ProfileId = profileId,
                    Prepare = args.Contains("--prepare", StringComparer.OrdinalIgnoreCase),
                    Sequential = sequential,
                    ReasoningModelId = Value(args, "--reasoning-model"), SpeechModelId = Value(args, "--speech-model"),
                    ModelCachePath = Value(args, "--model-cache"), AppDataPath = Value(args, "--app-data") });
                if (!state.Ready || state.Error is not null) throw new InvalidOperationException(state.Error ?? state.Note);
                crm = await RelationshipLookup.ReadAsync(crmMode == "mock", scenarioId, CancellationToken.None);
                for (var index = 0; index < turns; index++)
                    results.Add(await runtime.ProcessTurnAsync(scenarioId, index, captions, sequential));
                state = runtime.State;
            }
            else
            {
                if (crmMode == "mock") throw new ArgumentException("Diagnostics never call MCP. Select --replay or --live-test for a mock read.");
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
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var json = JsonSerializer.Serialize(result, Json);
        await File.WriteAllTextAsync(output, json);
        Console.WriteLine(json);
        return exitCode;
    }

    private static string? Value(string[] args, string name)
    {
        for (var index = 0; index + 1 < args.Length; index++)
            if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase))
                return !args[index + 1].StartsWith("--", StringComparison.Ordinal) ? args[index + 1] : throw new ArgumentException($"Missing value for {name}.");
        if (args.LastOrDefault()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true) throw new ArgumentException($"Missing value for {name}.");
        return null;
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
