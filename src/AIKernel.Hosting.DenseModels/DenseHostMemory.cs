using System.Runtime.InteropServices;

namespace AIKernel.Hosting;

/// <summary>Memory availability for directory-based CPU paging admission.</summary>
public static class DenseHostMemory
{
    /// <summary>Returns the currently available physical RAM, subject to a Linux cgroup limit when present.</summary>
    public static long AvailableBytes()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref status)) return checked((long)status.Available);
            throw new IOException("Windows could not report available physical RAM.");
        }

        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Available physical RAM cannot be established on this host.");

        long available = long.Parse(File.ReadLines("/proc/meminfo")
            .Single(line => line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], System.Globalization.CultureInfo.InvariantCulture) * 1024;
        const string limit = "/sys/fs/cgroup/memory.max";
        const string current = "/sys/fs/cgroup/memory.current";
        if (File.Exists(limit) && File.Exists(current) && long.TryParse(File.ReadAllText(limit), out long maximum)
            && long.TryParse(File.ReadAllText(current), out long used))
            available = Math.Min(available, Math.Max(0, maximum - used));
        return available;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length;
        internal uint Load;
        internal ulong Total;
        internal ulong Available;
        internal ulong PageFile;
        internal ulong AvailablePageFile;
        internal ulong Virtual;
        internal ulong AvailableVirtual;
        internal ulong Extended;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
