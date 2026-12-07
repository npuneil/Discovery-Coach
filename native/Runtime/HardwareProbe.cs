using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ZavaDiscoveryCoach.Runtime;

internal static class HardwareProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtended;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kibibytes);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? device, uint number, ref DisplayDevice info, uint flags);

    internal static HardwareInfo Read(IReadOnlyList<string>? providers = null, bool readGpuBudget = false)
    {
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string cpu = "Not detected";
        bool nvidia = false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpu = key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? cpu;
            for (uint index = 0; index < 32; index++)
            {
                var display = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, index, ref display, 0)) break;
                nvidia |= display.Description?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true;
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or IOException or PlatformNotSupportedException) { }
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory))
            throw new InvalidOperationException("Actual available host RAM could not be measured; live loading is disabled.");
        const double gb = 1024d * 1024 * 1024;
        providers ??= [];
        double? installed = GetPhysicallyInstalledSystemMemory(out ulong kib) && kib > 0 ? kib / 1048576d : null;
        return new(architecture, memory.TotalPhysical / gb, memory.AvailablePhysical / gb,
            providers.Contains(DevicePlans.Cuda, StringComparer.Ordinal), providers,
            "Installed capacity, Windows host RAM and driver-reported GPU memory are separate; never add them. " +
            "These profiles are not hardware emulation. No NPU acceleration is assumed.", cpu, nvidia, installed,
            readGpuBudget && architecture == "arm64" && nvidia ? NvidiaMemoryProbe.Read() : null);
    }
}
