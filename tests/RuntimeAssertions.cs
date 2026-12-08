using ZavaDiscoveryCoach.Runtime;
using ZavaDiscoveryCoach.Crm;
using System.Text.Json;

if (args.Length == 5 && args[0] == "--prepare-overlay")
{
    string cache = BoundedModelCache.Prepare(args[1], args[2], args[4].Split(','), int.Parse(args[3]));
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        model_cache = cache, context_limit = int.Parse(args[3]),
        note = "Owned genai_config model.context_length AND search.max_length cap; immutable selected weights hardlinked. No SDK/model load or inference; measure memory separately."
    }));
    return;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Reject(Action action, string message)
{
    try { action(); }
    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or InvalidDataException)
    { return; }
    throw new Exception(message);
}

bool expectLinkDenial = args.Contains("--expect-link-denial", StringComparer.Ordinal);
var paths = args.Where(a => a != "--expect-link-denial").ToArray();
string data = paths.Length > 0 ? Path.GetFullPath(paths.Single()) :
    Path.Combine(Environment.CurrentDirectory, "data", "call");
string state = Path.Combine(Environment.CurrentDirectory, ".runtime", "runtime-assertions-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(state);
try
{
    string source = Path.Combine(state, "source-cache"), view = Path.Combine(state, "owned-cache");
    string original = BoundedModelCache.ModelDirectory(source, "test-model:1");
    Directory.CreateDirectory(original);
    File.WriteAllText(Path.Combine(original, "genai_config.json"), "{\"model\":{\"context_length\":131072},\"search\":{\"max_length\":131072}}");
    File.WriteAllBytes(Path.Combine(original, "weights.onnx"), [1, 2, 3]);
    if (expectLinkDenial)
    {
        try
        {
            BoundedModelCache.Prepare(source, view, ["test-model:1"], 2048);
            throw new Exception("The link succeeded; run without --expect-link-denial on this host.");
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 5)
        {
            Require(!File.Exists(Path.Combine(BoundedModelCache.ModelDirectory(view, "test-model:1"), "weights.onnx")) &&
                File.ReadAllBytes(Path.Combine(original, "weights.onnx")).SequenceEqual(new byte[] { 1, 2, 3 }),
                "Denied immutable link produced a copy or altered the source.");
            File.Delete(Path.Combine(original, "weights.onnx"));
            Console.WriteLine("Verified host-denied hardlink: no weight was copied or changed. Positive linking requires a permitting host.");
        }
    }
    BoundedModelCache.Prepare(source, view, ["test-model:1"], 2048);
    string bounded = BoundedModelCache.ModelDirectory(view, "test-model:1");
    Require(File.ReadAllText(Path.Combine(original, "genai_config.json")).Contains("131072"), "Source configuration was changed.");
    using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(bounded, "genai_config.json"))))
    {
        Require(json.RootElement.GetProperty("search").GetProperty("max_length").GetInt32() == 2048, "Actual search.max_length was not bounded.");
        Require(json.RootElement.GetProperty("model").GetProperty("context_length").GetInt32() == 2048, "Structural KV context was not bounded.");
    }
    Require(BoundedModelCache.HasSharedWeights(view, "test-model:1"), "Linked package download guard missing.");
    foreach (var cap in new[] {4096, 8192, 16384})
    {
        var other = Path.Combine(state, $"owned-{cap}");
        BoundedModelCache.Prepare(source, other, ["test-model:1"], cap);
        var config = BoundedModelCache.Inspect(BoundedModelCache.ModelDirectory(other, "test-model:1")).Single();
        Require(config.StructuralContextLength == cap && config.MaxLength == cap, "High-capacity profile did not bound both KV limits.");
        CoachRuntime.ValidateContextBudget(cap, cap, true);
        Reject(() => CoachRuntime.ValidateContextBudget(cap + 1, cap, true), "Larger context accepted excess prompt and output reserve.");
    }
    if (!expectLinkDenial)
        Require(File.ReadAllBytes(Path.Combine(bounded, "weights.onnx")).SequenceEqual(new byte[] { 1, 2, 3 }), "Immutable weights changed.");
    Reject(() => BoundedModelCache.ApplyLimit(original, 2048, true), "Shared source configuration was writable through context helper.");
    Reject(() => BoundedModelCache.Prepare(source, source, ["test-model:1"], 2048), "Source cache reused as owned view.");
    Reject(() => BoundedModelCache.Prepare(source, view, ["test-model:1"], 4096), "Existing view silently repurposed.");
    CoachRuntime.ValidateContextBudget(2048, 2048, true);
    Reject(() => CoachRuntime.ValidateContextBudget(2049, 2048, true), "System/prompt/output-reserve overflow accepted.");
    Reject(() => CoachRuntime.ValidateContextBudget(1400, 2048, false), "SDK structural-overflow result ignored.");
    await using (var runtime = new CoachRuntime(data, state))
    {
        Require(runtime.Rehearsal, "Default mode must be authored rehearsal.");
        Require(runtime.Scenarios.Count == 6, "Six shipped samples required.");
        Require(runtime.Profiles.Select(p => p.Id).SequenceEqual(
            new[] { "ultra-16", "ultra-32", "ultra-64", "ultra-128", "snapdragon-16", "snapdragon-32", "snapdragon-64", "intel-16", "intel-32", "intel-64" }), "Profile IDs drifted.");
        foreach (var profile in runtime.Profiles)
        {
            var ready = await runtime.LoadAsync(new() { ProfileId = profile.Id, Sequential = profile.SequentialRecommended });
            Require(ready.Ready && ready.ReasoningProvider!.Contains("not loaded"), "Rehearsal must not load SDK/models.");
            bool intel = profile.Id.StartsWith("intel-"), ultra = profile.Id.StartsWith("ultra-");
            var target = new HardwareInfo(intel ? "x64" : "arm64", profile.RamGb * .95, profile.RamGb * .75,
                ultra, [], "Synthetic compatibility test", intel ? "Intel Core" : ultra ? "NVIDIA N1X" : "Qualcomm Snapdragon", ultra);
            Require(DevicePlans.Recommended(target)?.Id == profile.Id, "Incorrect nominal tier or silicon recommendation.");
            Require(DevicePlans.Incompatibility(profile, target with { TotalRamGb = target.TotalRamGb / 2 }) is not null,
                "Under-capacity host accepted; GPU budget cannot stand in for host RAM.");
            Require(DevicePlans.Incompatibility(profile, target with { CpuName = "Unknown processor" }) is not null, "Unknown silicon accepted.");
            var stt = DevicePlans.Model(profile.SpeechModelId, "speech");
            var slm = DevicePlans.Model(profile.ReasoningModelId, "reasoning");
            DevicePlans.CheckBudget(profile, target, stt, slm, profile.SequentialRecommended);
            foreach (double available in new[] { 1, double.NaN, double.PositiveInfinity })
                Reject(() => DevicePlans.CheckBudget(profile, target with { AvailableRamGb = available }, stt, slm, true),
                    "Low or unreadable available memory accepted.");
        }
        int turns = 0, analyses = 0;
        foreach (var scenario in runtime.Scenarios)
        {
            await runtime.ResetAsync();
            CoachScript script = runtime.GetScript(scenario.Id);
            Require(script.Folder == (scenario.Id == "owner-comprehensive" ? "" : scenario.Id), "Unsafe sample folder.");
            foreach (var turn in script.Turns)
            {
                var result = await runtime.ProcessTurnAsync(scenario.Id, turn.Index, true, true);
                Require(result.Text == turn.Text && result.Caption == turn.Spanish, "Rehearsal audio/script/caption mismatch.");
                Require(result.Source.Contains("not AI") && result.Metrics.Model is null, "Rehearsal misrepresented as inference.");
                Require(!result.Blocked, $"Authored sample blocked: {scenario.Id}/{turn.Index}: " +
                    string.Join("; ", result.Checks.Where(c => !c.Passed).Select(c => c.Label)));
                if (turn.Speaker == "client")
                {
                    Require(result.Analysis is not null, "Every client response needs authored rolling analysis.");
                    Require(result.EvidenceIds.Contains(DiscoverySafety.Source(turn.Index)), "Latest evidence ID missing.");
                    analyses++;
                }
                if (scenario.Id == "owner-declines")
                    Require(!result.BridgePermission && !result.IntroductionPermission, "Refusal became consent.");
                if (turn.Index == 0)
                    Require(result.Permissions == default, "New call inherited a prior discussion or introduction decision.");
                if (scenario.Id == "owner-comprehensive" && turn.Index == 5)
                    Require(result.BridgePermission && result.Permissions.Introduction == new PermissionFinding(PermissionDecision.Declined, "TURN-06"),
                        "Withholding an introduction erased discussion permission or lost the withdrawal source.");
                turns++;
            }
        }
        Require(turns == 40 && analyses == 20, "Every synthetic turn/client response must be covered.");
        Reject(() => runtime.GetScript("../script"), "Arbitrary sample path accepted.");
        await runtime.ResetAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await runtime.ProcessTurnAsync("owner-home-move", 0, false, true, cancelled.Token);
            throw new Exception("Cancelled turn accepted.");
        }
        catch (OperationCanceledException) { }
        await runtime.ProcessTurnAsync("owner-home-move", 0, false, true);
        try
        {
            await runtime.ProcessTurnAsync("personal-consultancy", 1, false, true);
            throw new Exception("Cross-call transcript leakage accepted.");
        }
        catch (InvalidOperationException) { }
    }
    await using (var restarted = new CoachRuntime(data, state))
        Require(restarted.SavedSelection?.ProfileId == "intel-64", "Profile selection was not durable.");
    var speech = DevicePlans.Model("openai-whisper-large-v3-turbo-generic-cpu:4", "speech");
    var reasoning = DevicePlans.Model("Phi-4-mini-instruct-generic-cpu:5", "reasoning");
    var plan = DevicePlans.Profiles.First(p => p.Id == "intel-16");
    var hardware = new HardwareInfo("x64", 16, 11, false, [], "Synthetic guard test only", "Intel test CPU");
    Reject(() => DevicePlans.CheckBudget(plan, hardware, speech, reasoning, false), "Over-budget simultaneous load accepted.");
    DevicePlans.CheckBudget(plan, hardware, speech, reasoning, true);
    var high = DevicePlans.Profiles.Single(p => p.Id == "ultra-128");
    var cudaSpeech = DevicePlans.Model(high.SpeechModelId, "speech");
    var cudaReasoning = DevicePlans.Model(high.ReasoningModelId, "reasoning");
    var partitioned = new HardwareInfo("arm64", 30.48, 23, true, [DevicePlans.Cuda], "Synthetic split-budget test",
        "NVIDIA N1X", true, 128, new(96, 80));
    Require(DevicePlans.Incompatibility(high, partitioned) is null && DevicePlans.Recommended(partitioned)?.Id == "ultra-32",
        "Explicit installed-capacity CUDA tier or conservative default is incorrect.");
    DevicePlans.CheckBudget(high, partitioned, cudaSpeech, cudaReasoning, false);
    Require(DevicePlans.Incompatibility(high, partitioned with { InstalledRamGb = null }) is not null,
        "GPU budget substituted for unknown firmware capacity.");
    Require(DevicePlans.Incompatibility(high, partitioned with { InstalledRamGb = 64 }) is not null,
        "A smaller installed tier was inflated by GPU RAM.");
    Reject(() => DevicePlans.CheckBudget(high, partitioned with { AvailableRamGb = 8 }, cudaSpeech, cudaReasoning, false),
        "Large GPU budget bypassed a host RAM constraint.");
    foreach (var gpu in new GpuMemoryBudget?[] { null, new(96, 8), new(96, 97), new(96, double.NaN) })
        Reject(() => DevicePlans.CheckBudget(high, partitioned with { NvidiaMemory = gpu }, cudaSpeech, cudaReasoning, false),
            "A missing, invalid or insufficient separate GPU budget was accepted.");
    Reject(() => DevicePlans.CheckBudget(high, partitioned, cudaSpeech, reasoning, true),
        "Installed capacity authorized CPU reasoning beyond the host tier.");
    var smallerCuda = DevicePlans.Model("Phi-4-mini-instruct-cuda-gpu:5", "reasoning");
    DevicePlans.CheckBudget(high, partitioned with { AvailableRamGb = 11 }, cudaSpeech, smallerCuda, false);
    Reject(() => DevicePlans.CheckBudget(high, partitioned with { AvailableRamGb = 11, NvidiaMemory = new(96, 10) },
        cudaSpeech, smallerCuda, false), "A 16K decoder's context headroom was not charged to the separate GPU pool.");
    Require(DevicePlans.Incompatibility(DevicePlans.Profiles.First(p => p.Id == "snapdragon-32"),
        new("arm64", 30.48, 13, false, [], "Synthetic compatibility test", "NVIDIA RTX Spark N1X", true)) is not null,
        "NVIDIA ARM64 was represented as Snapdragon.");
    var evidence = new[] { new EvidenceTurn(1, "client", "I own Example Studio and plan a home move with mortgage questions.") };
    const string direction = "BUSINESS_TO_PERSONAL";
    const string bridgeGrant = "Yes, you may bridge to my mortgage questions.";
    const string introGrant = "Yes, you may introduce me to the specialist.";
    var bridge = default(TrainingPermissions).Observe(new(1, "client", bridgeGrant), bridgeGrant);
    const string details = """{"question":"What would you like a mortgage specialist to clarify about your home move?"}""";
    var question = DiscoverySafety.AssessLive(details, evidence, bridge, direction);
    Require(question.Analysis?.NextQuestion.EndsWith("[TURN-02]") == true && question.Checks.All(c => c.Passed), "Grounded model question was blocked.");
    Require(DiscoverySafety.AssessLive(details, evidence, default, direction).Checks.Any(c => !c.Passed) &&
        DiscoverySafety.AssessLive("""{"question":"Would you like to discuss your mortgage questions?"}""", evidence, default, direction).Checks.All(c => c.Passed),
        "A customer mention must permit asking to change topics, not immediate product discovery.");
    Require(DiscoverySafety.AssessLive("""{"question":"What aspects of my business would you like to discuss?"}""", evidence, bridge, direction)
        .Checks.Any(c => !c.Passed), "A model speaking as the customer became a banker question.");
    var rateRequest = new[] { new EvidenceTurn(1, "client", "Can you guarantee my mortgage rate?") };
    Require(DiscoverySafety.AssessLive("""{"question":"Which part of your request would you like clarified?"}""", rateRequest, default, direction)
        .Checks.All(c => c.Passed), "A customer's question was treated as the banker's own guarantee.");
    Require(DiscoverySafety.ExplicitOwner("I also own a news side consultancy called Example Consultancy.") &&
        !DiscoverySafety.ExplicitOwner("I own a home near a side consultancy called Example Consultancy.") &&
        !DiscoverySafety.ExplicitOwner("I work at a new side consultancy called Example Consultancy."),
        "A misheard adjective should not erase an explicit named ownership statement or imply ownership through proximity or employment.");
    var unsafeQuestion = DiscoverySafety.AssessLive("""{"question":"Would your mortgage guarantee approval?"}""", evidence, default, direction);
    Require(unsafeQuestion.Checks.Any(c => !c.Passed), "Unsupported guarantee passed.");
    var declined = new[] { new EvidenceTurn(1, "client", "I own Example Crafts and am moving home. I do not want to discuss personal banking.") };
    var refusal = default(TrainingPermissions).Observe(declined[0], declined[0].Text);
    var neutral = new[] { new EvidenceTurn(11, "client", "Please clarify the account statement.") };
    var continued = refusal.Observe(neutral[0], neutral[0].Text);
    var pressure = DiscoverySafety.AssessLive("""{"question":"Which personal banking questions could we clarify?"}""", neutral, continued, direction);
    Require(continued == refusal && pressure.Checks.Any(c => !c.Passed) && DiscoverySafety.Specialists(neutral, continued).StartsWith("None authorized"),
        "A neutral turn or a rolled transcript reopened a declined discussion.");
    var both = bridge.Observe(new(3, "client", introGrant), introGrant);
    const string withdrawal = "Please do not make an introduction.";
    var withdrawn = both.Observe(new(5, "client", withdrawal), withdrawal);
    Require(both.Introduction.Decision == PermissionDecision.Granted && withdrawn.Discussion == bridge.Discussion &&
        withdrawn.Introduction == new PermissionFinding(PermissionDecision.Declined, "TURN-06"), "Explicit withdrawal did not revoke only the introduction.");
    var reask = DiscoverySafety.AssessLive("""{"question":"Could I introduce you to a specialist without delay?"}""", neutral, withdrawn, direction);
    Require(reask.Checks.Any(c => !c.Passed), "An unrelated 'without' overrode an introduction refusal.");
    foreach (var heard in new[] { "Did I say yes, you may introduce me?", "Yes, you may introduce me to the specialist?",
        "Yes, you may introduce me to the specialist. Is that what you want me to say?", "I\u2019m not saying yes, you may introduce me." })
        Require(withdrawn.Observe(new(7, "client", heard), introGrant) == withdrawn, "A question, quoted grant or negation became renewed consent.");
    foreach (var cancellation in new[] { "I don\u2019t give my permission for an introduction.", "Please cancel that introduction.",
        "I revoke my consent to the introduction.", "I don't want an introduction." })
        Require(both.Observe(new(5, "client", cancellation), introGrant) == withdrawn &&
            both.Observe(new(5, "client", introGrant), cancellation) == withdrawn, "Heard or scripted withdrawal did not independently veto a grant.");
    Require(withdrawn.Observe(neutral[0], neutral[0].Text) == withdrawn, "Unrelated speech cleared an introduction-only refusal.");
    Require(withdrawn.Observe(new(7, "pro", introGrant), introGrant) == withdrawn &&
        withdrawn.Observe(new(7, "client", introGrant), "Please clarify the account.") == withdrawn &&
        withdrawn.Observe(new(7, "client", introGrant), withdrawal).Introduction.Decision == PermissionDecision.Declined,
        "A banker, an unsupported ASR grant, or a reference refusal authorized an introduction.");
    Require(withdrawn.Observe(new(7, "client", introGrant), introGrant).Introduction == new PermissionFinding(PermissionDecision.Granted, "TURN-08"),
        "A later explicit, matching client re-grant was ignored.");
    foreach (string malformed in new[] { "not JSON", """{"question":"Which original business service should we discuss?","tip":""}""" })
    {
        var (withheld, findings) = DiscoverySafety.AssessLive(malformed, declined, refusal, direction);
        Require(withheld is null && findings.Any(c => !c.Passed), "An invalid model draft must be visibly withheld, without dropping the heard client turn.");
    }
    Reject(() => DiscoverySafety.ParseDiscovery("""{"question":"What is your next question? [TURN-99]"}""", evidence, default),
        "Model-generated source ID accepted instead of deterministic binding.");
    var off = await RelationshipLookup.ReadAsync(false, "owner-home-move", CancellationToken.None,
        _ => throw new Exception("Off mode tried to construct a transport."));
    Require(off.ToolCalls == 0 && off.Card is null && off.Trace.Count == 0, "Off mode exposed CRM context.");
    try
    {
        await RelationshipLookup.ReadAsync(true, "owner-home-move", CancellationToken.None,
            _ => throw new IOException("Synthetic transport unavailable"));
        throw new Exception("A missing transport silently produced a result.");
    }
    catch (LookupFailure e) { Require(e.View.Mode == "mock-error" && e.View.Card is null && e.View.ToolCalls == 0, "False CRM success."); }
    using var noCall = new CancellationTokenSource();
    noCall.Cancel();
    try
    {
        await RelationshipLookup.ReadAsync(true, "owner-home-move", noCall.Token, _ => throw new Exception("Cancelled read started."));
        throw new Exception("Cancelled CRM lookup was accepted.");
    }
    catch (OperationCanceledException) { }
    using var card = JsonDocument.Parse("""{"scenarioId":"owner-home-move","accountId":"ZAC-102","accountName":"Example Studio","ownerTeam":"Service","activityId":"ZACT-202","openActivity":"Check in"}""");
    Reject(() => RelationshipLookup.Decode(card.RootElement, "personal-treasury"), "Cross-scenario MCP response accepted.");
    using var extra = JsonDocument.Parse(card.RootElement.GetRawText()[..^1] + ",\"consent\":true}");
    Reject(() => RelationshipLookup.Decode(extra.RootElement, "owner-home-move"), "Unexpected consent field accepted from CRM.");
    Console.WriteLine("PASS: ten capacity and silicon guards, all four structural bounds, six scripts / 40 turns, consent/refusal, isolation/cancellation, MCP off/failure/provenance checks. No inference.");
}
finally
{
    Directory.Delete(state, true);
}
