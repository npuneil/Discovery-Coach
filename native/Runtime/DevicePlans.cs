namespace ZavaDiscoveryCoach.Runtime;

public sealed record ModelOption(string Id, string Title, string Role, string Provider, int PackageMb, double EstimatedWorkingGb, string Note);

public static class DevicePlans
{
    public const string Cpu = "CPUExecutionProvider";
    public const string Cuda = "CUDAExecutionProvider";
    public static IReadOnlyList<ModelOption> Models { get; } =
    [
        new("qwen2.5-0.5b-instruct-generic-cpu:4", "Qwen 0.5B CPU (experimental)", "reasoning", Cpu, 822, 2.2, "Low-memory experimental option, not a consent authority; strict gates still apply."),
        new("qwen2.5-1.5b-instruct-generic-cpu:4", "Qwen 1.5B CPU", "reasoning", Cpu, 1822, 3.8, "Explicit Prepare required if this verified catalog variant is not cached."),
        new("Phi-4-mini-instruct-generic-cpu:5", "Phi-4-mini CPU", "reasoning", Cpu, 4915, 7.0, "Requires owned structural and search context bounds; an output cap alone is not safe."),
        new("qwen2.5-7b-instruct-generic-cpu:4", "Qwen 7B CPU", "reasoning", Cpu, 0, 10.5, "Optional; package size not asserted; conservative working-set guard estimate."),
        new("Phi-4-mini-instruct-cuda-gpu:5", "Phi-4-mini CUDA", "reasoning", Cuda, 3686, 6.0, "Requires actual registered CUDA variant; no CPU substitution."),
        new("qwen2.5-7b-instruct-cuda-gpu:4", "Qwen 7B CUDA", "reasoning", Cuda, 4843, 10.0, "Ultra32 candidate; actual GPU memory must be checked separately. Model output never grants consent."),
        new("openai-whisper-tiny-generic-cpu:4", "Whisper tiny CPU", "speech", Cpu, 131, 0.7, "Low-memory speech comparison."),
        new("openai-whisper-base-generic-cpu:3", "Whisper base CPU", "speech", Cpu, 205, 1.0, "16GB capacity-plan speech baseline."),
        new("openai-whisper-small-generic-cpu:4", "Whisper small CPU", "speech", Cpu, 438, 1.7, "32GB / Ultra speech baseline."),
        new("openai-whisper-medium-generic-cpu:4", "Whisper medium CPU", "speech", Cpu, 937, 3.2, "Optional speech comparison."),
        new("openai-whisper-large-v3-turbo-generic-cpu:4", "Whisper large-v3-turbo CPU", "speech", Cpu, 1284, 4.2, "Optional; memory and latency must be measured."),
        new("openai-whisper-tiny-cuda-gpu:3", "Whisper tiny CUDA", "speech", Cuda, 85, 0.7, "CUDA media dependencies must already be prepared, or explicitly prepared."),
        new("openai-whisper-base-cuda-gpu:3", "Whisper base CUDA", "speech", Cuda, 123, 1.0, "Optional CUDA speech comparison."),
        new("openai-whisper-small-cuda-gpu:3", "Whisper small CUDA", "speech", Cuda, 301, 1.7, "Optional CUDA speech comparison; no silent CPU fallback.")
    ];

    public static IReadOnlyList<DeviceProfile> Profiles { get; } = MakeProfiles().ToArray();

    private static IEnumerable<DeviceProfile> MakeProfiles()
    {
        foreach (var (family, label) in new[] { ("ultra", "Ultra"), ("snapdragon", "Snapdragon"), ("intel", "Intel") })
        foreach (int ram in family == "ultra" ? new[] { 16, 32, 64, 128 } : new[] { 16, 32, 64 })
        {
            bool compact = ram == 16, cuda = !compact && family == "ultra";
            yield return new($"{family}-{ram}", $"{label} / {ram} GB / {(cuda ? "CUDA" : "CPU")}", ram,
                cuda ? "Native NVIDIA ARM64 with prepared CUDA. Host RAM and GPU budgets are separate." :
                    $"Native {label} CPU baseline. No NPU acceleration assumed.",
                compact ? "qwen2.5-1.5b-instruct-generic-cpu:4" : cuda ? "qwen2.5-7b-instruct-cuda-gpu:4" : "Phi-4-mini-instruct-generic-cpu:5",
                compact ? "openai-whisper-base-generic-cpu:3" : cuda ? "openai-whisper-small-cuda-gpu:3" : "openai-whisper-small-generic-cpu:4",
                compact, family == "intel" ? "x64" : "arm64", cuda ? Cuda : Cpu);
        }
    }

    public static DeviceProfile? Recommended(HardwareInfo hardware) =>
        Profiles.Where(p => Incompatibility(p, hardware) is null)
            .OrderBy(p => UsesPartitionedCapacity(p, hardware)).ThenByDescending(p => p.RamGb).FirstOrDefault();

    public static bool UsesPartitionedCapacity(DeviceProfile profile, HardwareInfo hardware) =>
        profile.RequiredProvider == Cuda && profile.Id.StartsWith("ultra-", StringComparison.Ordinal) &&
        hardware.Architecture == "arm64" && hardware.NvidiaDetected && hardware.CpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
        double.IsFinite(hardware.TotalRamGb) && hardware.TotalRamGb > 0 && hardware.TotalRamGb < profile.RamGb * .90 &&
        hardware.InstalledRamGb is { } installed && double.IsFinite(installed) && installed >= profile.RamGb * .90;

    public static ModelOption Model(string id, string role) =>
        Models.FirstOrDefault(m => m.Id == id && m.Role == role)
        ?? throw new ArgumentException($"Unsupported {role} model ID. Select a verified catalog variant; no substitution is permitted.");

    public static string? Incompatibility(DeviceProfile profile, HardwareInfo hardware)
    {
        if (profile.RequiredArchitecture != hardware.Architecture)
            return $"Profile requires {profile.RequiredArchitecture}; actual process architecture is {hardware.Architecture}.";
        if (profile.Id.StartsWith("ultra-", StringComparison.Ordinal) && (!hardware.NvidiaDetected ||
            !hardware.CpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
            return "Ultra profiles require native NVIDIA ARM64 silicon and a detected NVIDIA display device.";
        if (profile.Id.StartsWith("snapdragon-", StringComparison.Ordinal) &&
            !hardware.CpuName.Contains("Snapdragon", StringComparison.OrdinalIgnoreCase) &&
            !hardware.CpuName.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase))
            return "The actual ARM64 CPU is not identified as Qualcomm/Snapdragon. NVIDIA ARM64 is not represented as Snapdragon.";
        if (profile.Id.StartsWith("intel-", StringComparison.Ordinal) && !hardware.CpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            return "The actual CPU is not identified as Intel; the Intel device label cannot be claimed.";
        // Windows reports usable physical memory, slightly less than a nominal device tier.
        if ((!double.IsFinite(hardware.TotalRamGb) || hardware.TotalRamGb < profile.RamGb * .90) && !UsesPartitionedCapacity(profile, hardware))
            return $"This {profile.RamGb} GB target needs at least {profile.RamGb * .90:F1} GiB visible host RAM; detected {hardware.TotalRamGb:F1} GiB. Not adding GPU memory.";
        return null;
    }

    public static void CheckBudget(DeviceProfile profile, HardwareInfo hardware, ModelOption speech, ModelOption reasoning, bool sequential)
    {
        double selected = sequential ? Math.Max(speech.EstimatedWorkingGb, reasoning.EstimatedWorkingGb) :
            speech.EstimatedWorkingGb + reasoning.EstimatedWorkingGb;
        if (!double.IsFinite(hardware.TotalRamGb) || !double.IsFinite(hardware.AvailableRamGb) ||
            hardware.TotalRamGb <= 0 || hardware.AvailableRamGb <= 0 || hardware.AvailableRamGb > hardware.TotalRamGb)
            throw new InvalidOperationException("Cannot verify actual host memory; load declined.");
        // Keep the entire staging estimate on the host. A partitioned CUDA decoder's extra KV space is guarded on the GPU.
        bool partitioned = UsesPartitionedCapacity(profile, hardware);
        double contextHeadroom = Math.Max(0, profile.ContextLimitTokens - 4096) / 2048d;
        double required = selected + 2.5 + (partitioned ? 0 : contextHeadroom);
        double envelope = Math.Min(profile.RamGb * .8, hardware.TotalRamGb * .8);
        if (required > envelope || required > hardware.AvailableRamGb)
            throw new InvalidOperationException($"Memory guard declined loading: estimated selected peak plus OS and context headroom is {required:F1} GiB; " +
                $"capacity-plan envelope {envelope:F1}GB; actual available host RAM {hardware.AvailableRamGb:F1}GB. " +
                "Free RAM, select smaller models, or explicitly select sequential mode. Estimates are not measured device certification.");
        if (partitioned)
        {
            if (reasoning.Provider != Cuda)
                throw new InvalidOperationException("The selected Ultra capacity exceeds visible host RAM. Partitioned tiers require CUDA reasoning.");
            double speechGpu = speech.Provider == Cuda ? speech.EstimatedWorkingGb : 0;
            double gpuRequired = (sequential ? Math.Max(speechGpu, reasoning.EstimatedWorkingGb) : speechGpu + reasoning.EstimatedWorkingGb) + contextHeadroom + 1;
            CheckFreeGpu(hardware, gpuRequired);
        }
    }

    internal static void CheckFreeGpu(HardwareInfo hardware, double required)
    {
        if (hardware.NvidiaMemory is not { } gpu || !double.IsFinite(gpu.TotalGiB) || !double.IsFinite(gpu.FreeGiB) ||
            gpu.FreeGiB > gpu.TotalGiB || gpu.FreeGiB < required)
            throw new InvalidOperationException($"Partitioned Ultra requires a separately verified NVIDIA budget of at least {required:F1} GiB free. " +
                "GPU memory is unknown, ambiguous or insufficient. No host/GPU pooling or model fallback.");
    }
}
