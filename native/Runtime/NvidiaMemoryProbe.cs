using System.Runtime.InteropServices;

namespace ZavaDiscoveryCoach.Runtime;

internal static class NvidiaMemoryProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { public ulong Total, Free, Used; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo memory);

    internal static GpuMemoryBudget? Read()
    {
        try
        {
            if (nvmlInit_v2() != 0) return null;
            try
            {
                if (nvmlDeviceGetCount_v2(out uint count) != 0) return null;
                GpuMemoryBudget? result = null;
                for (uint i = 0; i < count; i++)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(i, out var device) != 0) return null;
                    if (nvmlDeviceGetMemoryInfo(device, out var mem) != 0 || mem.Total is 0 or ulong.MaxValue) continue;
                    // The EP does not identify an adapter here. Do not combine budgets or guess between GPUs.
                    if (result is not null || mem.Free > mem.Total) return null;
                    result = new(mem.Total / 1073741824d, mem.Free / 1073741824d);
                }
                return result;
            }
            finally { nvmlShutdown(); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return null; } // An unavailable driver budget must never authorize a partitioned profile.
    }
}
