using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

internal sealed record HostSample(double? Cpu, double? Ram, double? Disk, double? AvailableGb,
    bool PanelUp, bool RouterUp, double PanelMs, double RouterMs, double? Load1);

internal sealed class HostSampler
{
    private static readonly HttpClient Probes = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(3),
        MaxResponseContentBufferSize = 256 * 1024
    };
    private readonly object cpuGate = new();
    private (long Total, long Idle)? previous;

    public async Task<HostSample> ReadAsync(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cpu = OperatingSystem.IsLinux() ? ReadCpu() : null;
        var ram = OperatingSystem.IsLinux() ? TryRead(ReadMemory) : null;
        var load = OperatingSystem.IsLinux() ? TryRead(ReadLoad) : null;
        var disk = TryRead(() => ReadDisk(root));
        var probes = await Task.WhenAll(
            ProbeAsync("http://127.0.0.1:5097/api/health", true, ct),
            ProbeAsync("http://127.0.0.1:5098/app/apps.json", false, ct));
        return new(cpu, ram, disk?.Used, disk?.AvailableGb,
            probes[0].Up, probes[1].Up, probes[0].Ms, probes[1].Ms, load);
    }

    private double? ReadCpu()
    {
        lock (cpuGate)
        {
            var old = previous;
            previous = TryRead(() =>
            {
                var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 9 || fields[0] != "cpu") throw new InvalidDataException();
                // Guest counters are already included in user and nice. Idle includes iowait.
                var ticks = fields.Skip(1).Take(8).Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                return (ticks.Sum(), ticks[3] + ticks[4]);
            });
            if (previous is not { } current || old is not { } prior ||
                current.Total <= prior.Total || current.Idle < prior.Idle) return null;
            return UsedPercent(current.Total - prior.Total, current.Idle - prior.Idle);
        }
    }

    private static double ReadMemory()
    {
        long total = 0, available = -1;
        foreach (var line in File.ReadLines("/proc/meminfo"))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            if (fields[0] == "MemTotal:") total = long.Parse(fields[1], CultureInfo.InvariantCulture);
            if (fields[0] == "MemAvailable:") available = long.Parse(fields[1], CultureInfo.InvariantCulture);
            if (total > 0 && available >= 0) return UsedPercent(total, available);
        }
        throw new InvalidDataException();
    }

    private static double ReadLoad() =>
        double.Parse(File.ReadLines("/proc/loadavg").First().Split(' ')[0], CultureInfo.InvariantCulture);

    private static (double Used, double AvailableGb) ReadDisk(string root)
    {
        // On Linux DriveInfo queries the filesystem containing this path, including nested mounts.
        var volume = new DriveInfo(Path.GetFullPath(root));
        return (UsedPercent(volume.TotalSize, volume.TotalFreeSpace), volume.AvailableFreeSpace / 1_000_000_000d);
    }

    private static double UsedPercent(long total, long free) =>
        total > 0 ? Math.Clamp(100d * (1d - (double)free / total), 0, 100) : throw new InvalidDataException();

    private static T? TryRead<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or FormatException or OverflowException or InvalidOperationException) { return null; }
    }

    private static async Task<(bool Up, double Ms)> ProbeAsync(string url, bool panel, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var up = false;
        try
        {
            using var response = await Probes.GetAsync(url, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.OK)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var body = document.RootElement;
                up = body.ValueKind == JsonValueKind.Object && (!panel ||
                    body.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.ValueEquals("ok"));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { }
        return (up, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
}
