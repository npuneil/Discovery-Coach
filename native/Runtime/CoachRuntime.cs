using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AI.Foundry.Local;
using FoundryConfiguration = Microsoft.AI.Foundry.Local.Configuration;

namespace ZavaDiscoveryCoach.Runtime;

/// <summary>One selected model pair, in-process SDK inference, bounded call evidence, and no autonomous actions.</summary>
public sealed class CoachRuntime : IAsyncDisposable
{
    private readonly CoachData _data;
    private readonly string _stateDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource _call = new();
    private readonly List<EvidenceTurn> _transcript = [];
    private FoundryLocalManager? _manager;
    private IModel? _speech, _reasoning;
    private ModelOption? _speechOption, _reasoningOption;
    private bool _speechLoaded, _reasoningLoaded;
    private TrainingPermissions _permissions;
    private DeviceProfile _profile;
    private string? _activeScenario;
    private int _nextTurn, _generation, _disposed;
    private double? _loadMs;
    private bool _rehearsal = true;
    private bool _sequential;
    private LoadOptions? _loadedOptions;
    private string? _contextCache;
    private IReadOnlyList<ContextConfiguration> _contextConfigurations = [];

    public IReadOnlyList<DeviceProfile> Profiles => DevicePlans.Profiles;
    public IReadOnlyList<ModelOption> Models => DevicePlans.Models;
    public IReadOnlyList<ProductSource> ProductSources => Runtime.ProductSources.Catalog;
    public IReadOnlyList<CoachScenario> Scenarios => _data.Scenarios.Values.Select(s => s.Metadata).ToArray();
    public string DataDirectory => _data.Root;
    public HardwareInfo Hardware { get; private set; }
    public RuntimeState State { get; private set; } = new("not_loaded", null, null, null, null, null, false, null,
        "Authored rehearsal by default. Live models load only after explicit Load; downloads only after explicit Prepare.");
    public LoadOptions? SavedSelection { get; private set; }
    public bool Rehearsal
    {
        get => _rehearsal;
        set
        {
            if (_rehearsal == value) return;
            _rehearsal = value;
            CancelCall();
        }
    }

    public CoachRuntime(string dataDirectory, string? stateDirectory = null)
    {
        _data = new(dataDirectory);
        _stateDirectory = Path.GetFullPath(stateDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZavaDiscoveryCoach"));
        Directory.CreateDirectory(_stateDirectory);
        Hardware = HardwareProbe.Read();
        _profile = DevicePlans.Recommended(Hardware) ?? Profiles[0]; // Rehearsal is available even on an unsupported host.
        try
        {
            string path = Path.Combine(_stateDirectory, "selection.json");
            if (File.Exists(path))
            {
                var selection = JsonSerializer.Deserialize<LoadOptions>(File.ReadAllText(path));
                if (selection is not null && Profiles.Any(p => p.Id == selection.ProfileId))
                {
                    SavedSelection = selection with { Prepare = false };
                    _profile = Profiles.First(p => p.Id == selection.ProfileId);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        State = State with { ProfileId = _profile.Id };
    }

    public CoachScript GetScript(string scenarioId) => _data.Get(scenarioId).Script;

    public Task<HardwareInfo> DetectHardwareAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Hardware = HardwareProbe.Read(Hardware.RegisteredProviders, readGpuBudget: true);
        return Task.FromResult(Hardware);
    }

    private void CancelCall()
    {
        lock (_sync)
        {
            _call.Cancel();
            _call.Dispose();
            _call = new();
            _generation++;
        }
    }

    private (int Generation, CancellationToken Token) CallGeneration()
    {
        lock (_sync) return (_generation, _call.Token);
    }

    private void Check(int generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0 || generation != Volatile.Read(ref _generation))
            throw new OperationCanceledException("Call or model selection changed; no stale result was retained.", token);
    }

    private void ClearCall()
    {
        _transcript.Clear();
        _activeScenario = null;
        _nextTurn = 0;
        _permissions = default;
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        CancelCall();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { ClearCall(); }
        finally { _gate.Release(); }
    }

    public async Task<RuntimeState> LoadAsync(LoadOptions options, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(options);
        var profile = Profiles.FirstOrDefault(p => p.Id == options.ProfileId) ??
            throw new ArgumentException("Unknown device profile ID.");
        var reasoning = DevicePlans.Model(options.ReasoningModelId ?? profile.ReasoningModelId, "reasoning");
        var speech = DevicePlans.Model(options.SpeechModelId ?? profile.SpeechModelId, "speech");
        CancelCall();
        var current = CallGeneration();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, current.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            State = State with { Status = "unloading", Error = null, Note = "Releasing the old pair and SDK manager before selection changes." };
            await CloseManagerAsync().ConfigureAwait(false);
            ClearCall();
            _profile = profile;
            _reasoningOption = reasoning;
            _speechOption = speech;
            _sequential = options.Sequential;
            _loadedOptions = options;
            _contextConfigurations = [];
            Hardware = HardwareProbe.Read(readGpuBudget: !Rehearsal);
            if (Rehearsal)
            {
                _loadMs = null;
                State = new("ready", profile.Id, reasoning.Id, speech.Id, "not loaded (rehearsal)", "not loaded (rehearsal)",
                    options.Sequential, null,
                    $"Authored rehearsal. {profile.RamGb}GB capacity plan; actual host RAM remains {Hardware.TotalRamGb:F2}GB. " +
                    $"Context window: {profile.TranscriptWindow} turns; planned total context {profile.ContextLimitTokens} tokens. No SDK/model load or inference. " +
                    (DevicePlans.Incompatibility(profile, Hardware) ?? "")) { ContextLimitTokens = profile.ContextLimitTokens };
                SaveSelection(options);
                return State;
            }
            string? mismatch = DevicePlans.Incompatibility(profile, Hardware);
            if (mismatch is not null) throw new InvalidOperationException(mismatch);
            if ((speech.Provider == DevicePlans.Cuda || reasoning.Provider == DevicePlans.Cuda) && !profile.Id.StartsWith("ultra-", StringComparison.Ordinal))
                throw new InvalidOperationException("CUDA overrides require the actual Ultra CUDA profile; no hardware substitution.");
            DevicePlans.CheckBudget(profile, Hardware, speech, reasoning, options.Sequential);
            State = new("loading", profile.Id, reasoning.Id, speech.Id, null, null, options.Sequential, null,
                "Only the selected speech/reasoning pair will be prepared. No silent model/provider fallback.");
            var clock = Stopwatch.StartNew();
            await OpenManagerAsync(options, linked.Token).ConfigureAwait(false);
            _speech = await ResolveAsync(speech, options.Prepare, linked.Token).ConfigureAwait(false);
            _reasoning = await ResolveAsync(reasoning, options.Prepare, linked.Token).ConfigureAwait(false);
            await EnsureSpeechAsync(linked.Token).ConfigureAwait(false);
            if (!options.Sequential) await EnsureReasoningAsync(linked.Token).ConfigureAwait(false);
            Check(current.Generation, linked.Token);
            _loadMs = clock.Elapsed.TotalMilliseconds;
            State = new("ready", profile.Id, _reasoning.Id, _speech.Id, ActualProvider(_reasoning), ActualProvider(_speech),
                options.Sequential, null,
                $"Selected pair ready. {profile.TranscriptWindow}-turn evidence window; total model.context_length AND search.max_length={profile.ContextLimitTokens} " +
                $"in owned configuration copies at {_contextCache}; source cache untouched. " +
                (options.Sequential ? "Sequential mode unloads speech before reasoning and reasoning before speech; increased load latency is intentional. " :
                    "The selected pair may coexist; actual host RAM was checked. ") +
                "Memory estimates are guards, not device benchmarks. Nonessential SDK telemetry disabled; local SDK operational logs may still exist.")
                { ContextLimitTokens = profile.ContextLimitTokens, ContextCacheDirectory = _contextCache,
                    ContextConfigurations = _contextConfigurations };
            SaveSelection(options);
            return State;
        }
        catch (Exception exception)
        {
            await CloseManagerAsync().ConfigureAwait(false);
            State = State with { Status = exception is OperationCanceledException ? "cancelled" : "error",
                Error = exception.Message, Note = "No model, provider or authored fallback was substituted." };
            throw;
        }
        finally { _gate.Release(); }
    }

    private void SaveSelection(LoadOptions options)
    {
        SavedSelection = options with { Prepare = false };
        string path = Path.Combine(_stateDirectory, "selection.json");
        string next = path + ".new";
        File.WriteAllText(next, JsonSerializer.Serialize(SavedSelection));
        File.Move(next, path, true);
    }

    private static string ActualProvider(IModel model) => model.Info.Runtime?.ExecutionProvider ?? "unknown";

    private async Task OpenManagerAsync(LoadOptions options, CancellationToken token)
    {
        string data = Path.GetFullPath(options.AppDataPath ?? _stateDirectory);
        string source = Path.GetFullPath(options.ModelCachePath ?? Path.Combine(data, "models"));
        Directory.CreateDirectory(data);
        string cache = BoundedModelCache.Prepare(source,
            Path.Combine(data, "bounded-models", "context-" + _profile.ContextLimitTokens),
            [_speechOption!.Id, _reasoningOption!.Id], _profile.ContextLimitTokens);
        _contextCache = cache;
        bool cudaNeeded = _speechOption.Provider == DevicePlans.Cuda || _reasoningOption.Provider == DevicePlans.Cuda;
        if (cudaNeeded) await CudaSupplement.EnsureAsync(data, options.Prepare, token).ConfigureAwait(false);
        if (FoundryLocalManager.IsInitialized)
            throw new InvalidOperationException("Foundry Local is already initialized by another in-process owner. Restart rather than reuse an unknown configuration.");
        FoundryConfiguration.WebService? web = null;
        if (!options.Prepare)
        {
            // SDK 2.1's cache-only catalog mode; no endpoint is started and inference is in-process.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int unusedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            web = new() { ExternalUrl = new Uri($"http://127.0.0.1:{unusedPort}") };
        }
        await FoundryLocalManager.CreateAsync(new FoundryConfiguration
        {
            AppName = "zava-discovery-coach",
            AppDataDir = data,
            ModelCacheDir = cache,
            LogsDir = Path.Combine(data, "logs"),
            DisableNonessentialTelemetry = true,
            AdditionalSettings = new Dictionary<string, string> { ["DisableRegionFallback"] = "true" },
            Web = web
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, token).ConfigureAwait(false);
        _manager = FoundryLocalManager.Instance;
        if (cudaNeeded && !_manager.DiscoverEps().Any(ep => ep.Name == DevicePlans.Cuda && ep.IsRegistered))
        {
            bool installed = File.Exists(Path.Combine(data, "ep", "cuda-ep", "active"));
            if (!installed && !options.Prepare)
                throw new InvalidOperationException("CUDA provider is not prepared; explicitly Prepare it. CPU substitution is disabled.");
            await _manager.DownloadAndRegisterEpsAsync([DevicePlans.Cuda], (_, _) => { }, token).ConfigureAwait(false);
        }
        var registered = _manager.DiscoverEps().Where(ep => ep.IsRegistered).Select(ep => ep.Name).Distinct().ToArray();
        Hardware = HardwareProbe.Read(registered);
        if (cudaNeeded && !Hardware.CudaRegistered)
            throw new InvalidOperationException("The selected CUDA provider is not actually registered. No acceleration or fallback is claimed.");
    }

    private async Task<IModel> ResolveAsync(ModelOption option, bool prepare, CancellationToken token)
    {
        var catalog = await _manager!.GetCatalogAsync().ConfigureAwait(false);
        IModel? model = await catalog.GetModelVariantAsync(option.Id).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (model is null || ActualProvider(model) != option.Provider)
            throw new InvalidOperationException($"Exact model/provider unavailable: {option.Id} / {option.Provider}. No substitution is allowed.");
        if (!await model.IsCachedAsync().ConfigureAwait(false))
        {
            if (BoundedModelCache.HasSharedWeights(_contextCache!, option.Id))
                throw new InvalidOperationException(option.Id + " is not recognized as cached in the bounded view. Refusing any download over shared immutable weights.");
            if (!prepare) throw new InvalidOperationException(option.Id + " is not cached. Explicit Prepare is required to download it.");
            await model.DownloadAsync(_ => { }, token).ConfigureAwait(false);
        }
        string actual = Path.GetFullPath(await model.GetPathAsync(token).ConfigureAwait(false));
        if (!actual.StartsWith(_contextCache! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SDK resolved a model outside the owned bounded cache; live loading is blocked.");
        if (option.Role == "reasoning")
        {
            BoundedModelCache.ApplyLimit(actual, _profile.ContextLimitTokens, required: true);
            _contextConfigurations = BoundedModelCache.Inspect(actual);
            if (_contextConfigurations.Any(c => c.MaxLength != _profile.ContextLimitTokens || c.StructuralContextLength != _profile.ContextLimitTokens))
                throw new InvalidOperationException("The actual owned generation configuration does not match the selected total context bound.");
        }
        if (!await model.IsCachedAsync().ConfigureAwait(false))
            throw new InvalidOperationException("The SDK did not recognize the bounded package as cached; no download or unbounded fallback was attempted.");
        return model;
    }

    private void CheckCurrentMemory(ModelOption option)
    {
        bool splitGpu = option.Provider == DevicePlans.Cuda && DevicePlans.UsesPartitionedCapacity(_profile, Hardware);
        Hardware = HardwareProbe.Read(Hardware.RegisteredProviders, readGpuBudget: splitGpu);
        if (Hardware.AvailableRamGb < option.EstimatedWorkingGb + 1.5)
            throw new InvalidOperationException($"Available host RAM {Hardware.AvailableRamGb:F1}GB is below the " +
                $"{option.EstimatedWorkingGb + 1.5:F1}GB guarded load estimate. No smaller model is substituted.");
        if (splitGpu)
            DevicePlans.CheckFreeGpu(Hardware, option.EstimatedWorkingGb + 1 +
                (option.Role == "reasoning" ? Math.Max(0, _profile.ContextLimitTokens - 4096) / 2048d : 0));
    }

    private async Task EnsureSpeechAsync(CancellationToken token)
    {
        if (_sequential && _reasoningLoaded)
        {
            await _reasoning!.UnloadAsync().ConfigureAwait(false);
            _reasoningLoaded = false;
        }
        if (_speechLoaded) return;
        CheckCurrentMemory(_speechOption!);
        await _speech!.LoadAsync().ConfigureAwait(false);
        _speechLoaded = true;
        token.ThrowIfCancellationRequested();
    }

    private async Task EnsureReasoningAsync(CancellationToken token)
    {
        if (_sequential && _speechLoaded)
        {
            await _speech!.UnloadAsync().ConfigureAwait(false);
            _speechLoaded = false;
        }
        if (_reasoningLoaded) return;
        CheckCurrentMemory(_reasoningOption!);
        await _reasoning!.LoadAsync().ConfigureAwait(false);
        _reasoningLoaded = true;
        token.ThrowIfCancellationRequested();
    }

    private sealed record Generation(string Text, double Ms, double? FirstMs, int? Tokens, ContextBudget Budget);

    private async Task<Generation> GenerateAsync(string system, string user, int maximumTokens, CancellationToken token, string phase = "discovery")
    {
        await EnsureReasoningAsync(token).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        double? first = null;
        var text = new StringBuilder();
        using var session = new ChatSession(_reasoning!);
        session.SetOptions(new RequestOptions { Search = new SearchOptions
            { Temperature = 0.0f, DoSample = false, MaxOutputTokens = maximumTokens } });
        session.SetStreaming(true);
        using var request = new Request();
        request.AddItem(new MessageItem(MessageRole.System, [new TextItem(system)]));
        request.AddItem(new MessageItem(MessageRole.User, [new TextItem(user)]));
        var preflight = await session.PreflightRequestAsync(request, token).ConfigureAwait(false);
        if (preflight.ContextLimitTokens > _profile.ContextLimitTokens)
            throw new InvalidOperationException($"Unsafe structural context: SDK reports {preflight.ContextLimitTokens}, above the owned {_profile.ContextLimitTokens}-token cap. No generation or fallback attempted.");
        ValidateContextBudget(preflight.RequiredTokens, _profile.ContextLimitTokens, preflight.Fits);
        var budget = new ContextBudget(phase, preflight.PromptTokens, preflight.OutputReserveTokens, preflight.RequiredTokens,
            _profile.ContextLimitTokens, preflight.ContextLimitTokens);
        await using var response = session.ProcessStreamingRequestAsync(request, token);
        await foreach (var item in response.WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (item is TextItem { Type: TextItemType.Default } visible && !string.IsNullOrEmpty(visible.Text))
            {
                first ??= clock.Elapsed.TotalMilliseconds;
                text.Append(visible.Text);
            }
        }
        using var final = await response.FinalResponse.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (final.FinishReason != FinishReason.Stop || text.Length == 0)
            throw new InvalidOperationException($"Local model did not complete a visible answer: finish={final.FinishReason}, visible characters={text.Length}. No partial or authored fallback accepted.");
        return new(text.ToString().Trim(), clock.Elapsed.TotalMilliseconds, first, final.GetUsage()?.CompletionTokens, budget);
    }

    internal static void ValidateContextBudget(long requiredTokens, int configuredLimit, bool structuralFit)
    {
        if (!structuralFit || requiredTokens < 1 || requiredTokens > configuredLimit)
            throw new InvalidOperationException($"Context overflow: the exact SDK prompt plus output reserve requires {requiredTokens} tokens; " +
                $"owned total context is {configuredLimit}. No truncation, generation, or authored fallback was attempted.");
    }

    private async Task<string> TranscribeAsync(string file, CancellationToken token)
    {
        await EnsureSpeechAsync(token).ConfigureAwait(false);
        using var session = new AudioSession(_speech!);
        using var request = new Request();
        request.AddItem(TextItem.OpenAIJson(JsonSerializer.Serialize(new { model = _speech!.Id, filename = file, language = "en" })));
        using var response = await session.ProcessRequestAsync(request).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string raw = response.GetItem(0) switch { SpeechResultItem speech => speech.Text, TextItem text => text.Text, _ => "" };
        if (raw.TrimStart().StartsWith('{'))
        {
            using var json = JsonDocument.Parse(raw);
            raw = json.RootElement.TryGetProperty("text", out var field) ? field.GetString() ?? "" : "";
        }
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1200)
            throw new InvalidOperationException("Speech returned no bounded transcript. Authored text was not substituted.");
        return raw.Trim();
    }

    public async Task<CoachTurnResult> ProcessTurnAsync(string scenarioId, int index, bool captions, bool sequential,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var data = _data.Get(scenarioId);
        if (index < 0 || index >= data.Script.Turns.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var current = CallGeneration();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, current.Token);
        linked.CancelAfter(TimeSpan.FromMinutes(5));
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Check(current.Generation, linked.Token);
            if (_activeScenario is not null && _activeScenario != scenarioId)
                throw new InvalidOperationException("Reset before switching scenarios; prior-call evidence is never reused.");
            if (index != _nextTurn)
                throw new InvalidOperationException("Turns must be processed in script order. Reset to replay the call.");
            var turn = data.Script.Turns[index];
            var clock = Stopwatch.StartNew();
            double? asrMs = null, reasoningMs = null, captionMs = null, firstMs = null;
            int? outputTokens = null;
            var budgets = new List<ContextBudget>();
            string text, source;
            string? caption = null;
            CoachAnalysis? analysis = null;
            if (Rehearsal)
            {
                if (_manager is not null) await CloseManagerAsync().ConfigureAwait(false);
                text = turn.Text;
                source = "authored rehearsal (not AI)";
                if (captions) caption = turn.Spanish;
            }
            else
            {
                if (State.Status != "ready" || _speech is null || _reasoning is null || _loadedOptions is null)
                    throw new InvalidOperationException("Explicitly Load the selected live pair first.");
                if (_sequential != sequential)
                {
                    Hardware = HardwareProbe.Read(Hardware.RegisteredProviders, readGpuBudget: true);
                    DevicePlans.CheckBudget(_profile, Hardware, _speechOption!, _reasoningOption!, sequential);
                    _sequential = sequential;
                    State = State with { Sequential = sequential };
                }
                var phase = Stopwatch.StartNew();
                text = await TranscribeAsync(_data.AudioPath(data.Script, turn), linked.Token).ConfigureAwait(false);
                asrMs = phase.Elapsed.TotalMilliseconds;
                source = "local SDK speech + model discovery";
                if (captions)
                {
                    var translated = await GenerateAsync(
                        "Translate this synthetic banker/customer statement faithfully into Spanish, using formal usted. " +
                        "Preserve consent, negations, uncertainty and disclosures. No additions, notes, advice or labels. Return only the translation.",
                        text, 240, linked.Token, "caption").ConfigureAwait(false);
                    if (translated.Text.Length == 0 || translated.Text.Length > text.Length * 4 + 80)
                        throw new InvalidDataException("Translation failed bounds checks; no authored caption substituted.");
                    caption = translated.Text;
                    captionMs = translated.Ms;
                    outputTokens = translated.Tokens;
                    budgets.Add(translated.Budget);
                }
            }
            var heard = new EvidenceTurn(index, turn.Speaker, text);
            var candidate = _transcript.Append(heard).TakeLast(_profile.TranscriptWindow).ToArray();
            var permissions = _permissions.Observe(heard, turn.Text);
            IReadOnlyList<GateCheck> checks = [];
            if (turn.Speaker == "client")
            {
                if (Rehearsal)
                {
                    if (!data.Rehearsal.TryGetValue(index + 1, out analysis))
                        throw new InvalidDataException("No authored rolling analysis exists for this scripted client response.");
                    checks = DiscoverySafety.Gate(analysis, candidate, permissions, data.Metadata.Direction);
                }
                else
                {
                    var prompt = DiscoverySafety.Prompt(candidate, permissions, data.Metadata.Direction);
                    var generation = await GenerateAsync(prompt.System, prompt.User, 240, linked.Token).ConfigureAwait(false);
                    reasoningMs = generation.Ms;
                    firstMs = generation.FirstMs;
                    outputTokens = outputTokens is null ? generation.Tokens : outputTokens + generation.Tokens;
                    budgets.Add(generation.Budget);
                    (analysis, checks) = DiscoverySafety.AssessLive(generation.Text, candidate, permissions, data.Metadata.Direction);
                }
            }
            bool blocked = checks.Any(check => !check.Passed);
            Check(current.Generation, linked.Token);
            _transcript.Clear();
            _transcript.AddRange(candidate);
            _activeScenario = scenarioId;
            _nextTurn++;
            _permissions = permissions;
            Hardware = HardwareProbe.Read(Hardware.RegisteredProviders);
            using var process = Process.GetCurrentProcess();
            string? actualModel = Rehearsal ? null : turn.Speaker == "client" || captions ? _reasoning!.Id : _speech!.Id;
            string? provider = Rehearsal ? null : turn.Speaker == "client" || captions ? ActualProvider(_reasoning!) : ActualProvider(_speech!);
            var metrics = new RuntimeMetrics(_loadMs, clock.Elapsed.TotalMilliseconds, firstMs, outputTokens, actualModel, provider,
                provider == DevicePlans.Cuda ? "GPU (CUDA)" : provider == DevicePlans.Cpu ? "CPU" : null,
                process.PrivateMemorySize64, process.WorkingSet64, Hardware.AvailableRamGb, asrMs, reasoningMs, captionMs)
                { ContextBudgets = budgets };
            var signals = candidate.SelectMany(DiscoverySafety.Signals).Concat(permissions.Signals()).ToArray();
            return new(scenarioId, index, turn.Speaker, text, source, caption,
                signals, blocked ? null : analysis, checks, metrics,
                DiscoverySafety.Note + DiscoverySafety.DisclosureFor(candidate) + " " + DiscoverySafety.Confirmation +
                (blocked ? " Suggestion withheld by deterministic gates; no authored live fallback." : "") +
                $" Context is bounded to {_profile.TranscriptWindow} turns. Interactive sessions are not auto-saved. Explicitly requested test/benchmark reports contain synthetic transcripts and model outputs; SDK operational logs may also exist.",
                blocked)
            {
                Permissions = permissions,
                EvidenceIds = candidate.Where(t => t.Speaker == "client").Select(t => DiscoverySafety.Source(t.Index)).ToArray(),
                Specialist = DiscoverySafety.Specialists(candidate, permissions),
                ProductSources = ProductSources.Where(p => signals.Any(s => s.Id == p.Topic)).ToArray()
            };
        }
        finally { _gate.Release(); }
    }

    private async Task CloseManagerAsync()
    {
        try
        {
            if (_speechLoaded && _speech is not null) await _speech.UnloadAsync().ConfigureAwait(false);
            if (_reasoningLoaded && _reasoning is not null) await _reasoning.UnloadAsync().ConfigureAwait(false);
        }
        finally
        {
            _speechLoaded = _reasoningLoaded = false;
            _speech = _reasoning = null;
            if (_manager is not null)
            {
                var manager = _manager;
                _manager = null;
                await Task.Run(manager.Dispose).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancelCall();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ClearCall();
            await CloseManagerAsync().ConfigureAwait(false);
            _call.Dispose();
            State = State with { Status = "disposed", Note = "Selected model handles unloaded; SDK manager disposed." };
        }
        finally { _gate.Release(); }
    }
}
