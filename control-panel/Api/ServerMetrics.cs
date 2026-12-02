using System.Runtime.InteropServices;
using SoftwareFactory.Core;

internal sealed class ServerMetrics(FactoryStore store)
{
    private readonly object gate = new();
    private (ulong Total, ulong Idle)? previous;
    private DateTimeOffset previousAt;
    private double? lastCpu;

    public object Sample()
    {
        double? cpu;
        var current = ReadCpu();
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (current is { } sample && (previous is null || now - previousAt >= TimeSpan.FromSeconds(1)))
            {
                if (previous is { } old && sample.Total > old.Total && sample.Idle >= old.Idle)
                    lastCpu = Math.Clamp(100d * (1d - (double)(sample.Idle - old.Idle) / (sample.Total - old.Total)), 0, 100);
                previous = sample;
                previousAt = now;
            }
            cpu = current is null ? null : lastCpu;
        }
        var memory = ReadMemory();
        object? disk = null;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var drive = DriveInfo.GetDrives().Where(item => store.Root.Equals(Path.TrimEndingDirectorySeparator(item.Name), comparison)
                    || store.Root.StartsWith(Path.EndsInDirectorySeparator(item.Name) ? item.Name : item.Name + Path.DirectorySeparatorChar, comparison))
                .OrderByDescending(item => item.Name.Length).First();
            var total = drive.TotalSize;
            var used = total - drive.TotalFreeSpace;
            if (total > 0) disk = new { usedBytes = used, totalBytes = total, percent = Math.Clamp(100d * used / total, 0, 100) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        return new { sampledAt = DateTimeOffset.UtcNow, cpu = new { percent = cpu, cores = Environment.ProcessorCount }, memory, disk };
    }

    private static (ulong Total, ulong Idle)? ReadCpu()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var parts = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 || parts[0] != "cpu") return null;
                var values = parts.Skip(1).Take(8).Select(ulong.Parse).ToArray();
                var idle = values[3] + (values.Length > 4 ? values[4] : 0);
                return (values.Aggregate(0UL, (sum, value) => sum + value), idle);
            }
            if (OperatingSystem.IsWindows() && GetSystemTimes(out var idleTime, out var kernel, out var user))
                return (kernel + user, idleTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or InvalidOperationException) { }
        return null;
    }

    private static object? ReadMemory()
    {
        try
        {
            ulong total, available;
            if (OperatingSystem.IsLinux())
            {
                var values = File.ReadLines("/proc/meminfo")
                    .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Where(parts => parts.Length >= 2 && parts[0] is "MemTotal:" or "MemAvailable:")
                    .ToDictionary(parts => parts[0], parts => ulong.Parse(parts[1]) * 1024);
                if (!values.TryGetValue("MemTotal:", out total) || !values.TryGetValue("MemAvailable:", out available)) return null;
            }
            else if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (!GlobalMemoryStatusEx(ref status)) return null;
                total = status.TotalPhysical;
                available = status.AvailablePhysical;
            }
            else return null;
            if (total == 0 || available > total) return null;
            var used = total - available;
            return new { usedBytes = used, totalBytes = total, percent = 100d * used / total };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or ArgumentException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
