namespace ZavaDiscoveryCoach.Runtime;

public sealed record DeviceProfile(
    string Id, string Title, int RamGb, string Compatibility,
    string ReasoningModelId, string SpeechModelId, bool SequentialRecommended,
    string RequiredArchitecture, string RequiredProvider)
{
    public string Name => Title;
    public int TranscriptWindow => RamGb switch { 16 => 8, 32 => 16, 64 => 24, 128 => 32, _ => throw new InvalidOperationException("Unknown capacity tier.") };
    public int ContextLimitTokens => RamGb switch { 16 => 2048, 32 => 4096, 64 => 8192, 128 => 16384, _ => throw new InvalidOperationException("Unknown capacity tier.") };
    public bool CaptionsDefault => RamGb > 16;
}

public sealed record HardwareInfo(
    string Architecture, double TotalRamGb, double AvailableRamGb,
    bool CudaRegistered, IReadOnlyList<string> RegisteredProviders, string Note,
    string CpuName = "Not detected", bool NvidiaDetected = false, double? InstalledRamGb = null, GpuMemoryBudget? NvidiaMemory = null);

public sealed record GpuMemoryBudget(double TotalGiB, double FreeGiB);

public sealed record CoachScenario(
    string Id, string Title, string Direction, string Summary, int TurnCount, IReadOnlyList<string> Topics);

public sealed record CoachTurn(
    int Index, string Speaker, string SpeakerLabel, string File, double Seconds, string Text, string Spanish);

public sealed record CoachScript(
    string Id, string Title, string Folder, string Voices, IReadOnlyList<CoachTurn> Turns);

public sealed record CoachSignal(string Id, string Kind, string Label, string SourceId);
public sealed record GateCheck(string Label, bool Passed);
public sealed record ContextConfiguration(string Path, int MaxLength, string Sha256, int? StructuralContextLength = null);
public sealed record ContextBudget(string Phase, long PromptTokens, long OutputReserveTokens,
    long RequiredTokens, int ConfiguredLimitTokens, long ReportedStructuralLimitTokens);
public sealed record CoachAnalysis(
    string Need, IReadOnlyList<string> OpenItems, string Sentiment, string NextQuestion, string Tip);

public sealed record RuntimeMetrics(
    double? LoadMs, double? ElapsedMs, double? FirstTextMs, int? OutputTokens,
    string? Model, string? Provider, string? Device, long? PrivateBytes, long? WorkingSetBytes,
    double AvailableRamGb, double? AsrMs, double? ReasoningMs, double? CaptionMs)
{
    public IReadOnlyList<ContextBudget> ContextBudgets { get; init; } = [];
}

public sealed record RuntimeState(
    string Status, string? ProfileId, string? ReasoningModelId, string? SpeechModelId,
    string? ReasoningProvider, string? SpeechProvider, bool Sequential, string? Error, string Note)
{
    public bool Ready => Status == "ready";
    public int? ContextLimitTokens { get; init; }
    public string? ContextCacheDirectory { get; init; }
    public IReadOnlyList<ContextConfiguration> ContextConfigurations { get; init; } = [];
}

public sealed record CoachTurnResult(
    string ScenarioId, int Index, string Speaker, string Text, string Source, string? Caption,
    IReadOnlyList<CoachSignal> Signals, CoachAnalysis? Analysis, IReadOnlyList<GateCheck> Checks,
    RuntimeMetrics Metrics, string Note, bool Blocked)
{
    public string Transcript => Text;
    public string? Need => Analysis?.Need;
    public string? NextQuestion => Analysis?.NextQuestion;
    public TrainingPermissions Permissions { get; init; }
    public bool BridgePermission => Permissions.Discussion.Decision == PermissionDecision.Granted;
    public bool IntroductionPermission => Permissions.Introduction.Decision == PermissionDecision.Granted;
    public IReadOnlyList<string> EvidenceIds { get; init; } = [];
    public string Specialist { get; init; } = "Human banker review; no automatic referral";
    public IReadOnlyList<ProductSource> ProductSources { get; init; } = [];
}

public sealed record LoadOptions
{
    public string ProfileId { get; init; } = "ultra-32";
    public bool Prepare { get; init; }
    public bool Sequential { get; init; }
    public string? ModelCachePath { get; init; }
    public string? AppDataPath { get; init; }
    public string? ReasoningModelId { get; init; }
    public string? SpeechModelId { get; init; }
}
