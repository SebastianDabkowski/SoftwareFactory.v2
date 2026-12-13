using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Diagnostics.NETCore.Client;
using static JournalReader;

internal sealed class WebSupervisor
{
    private const int MaxSessions = 16;
    private sealed record Endpoint(string Project, string Environment, int Port);
    private sealed record Target(int Pid, long StartTicks, Endpoint Endpoint);
    private sealed record Watch(Task Task, CancellationTokenSource Stop);

    public async Task RunAsync(string projectsDirectory, Action<string, string, WebFault> add, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return;
        var active = new Dictionary<Target, Watch>();
        var announced = new HashSet<Target>();
        var nextWarning = DateTimeOffset.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var targets = await DiscoverAsync(projectsDirectory, ct);
                    announced.IntersectWith(targets);
                    foreach (var (target, watch) in active.ToArray())
                    {
                        if (watch.Task.IsCompleted)
                        {
                            watch.Stop.Dispose();
                            active.Remove(target);
                        }
                        else if (!targets.Contains(target))
                            watch.Stop.Cancel();
                    }
                    foreach (var target in targets.OrderByDescending(t => t.Endpoint.Environment == "portal"))
                    {
                        // Never attach a second reader during a restart, even if Linux reused a PID.
                        if (active.Count == MaxSessions) break;
                        if (target.Endpoint.Environment != "portal"
                            && active.Keys.Count(t => t.Endpoint.Environment != "portal") >= MaxSessions - 1) break;
                        if (active.Keys.Any(t => t.Pid == target.Pid)) continue;
                        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var announce = announced.Add(target);
                        active[target] = new(Task.Run(() => WatchAsync(target, add, announce, stop.Token)), stop);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // EventPipe availability must not affect ingestion of other telemetry.
                    if (DateTimeOffset.UtcNow >= nextWarning)
                    {
                        Console.Error.WriteLine("Web diagnostics discovery unavailable; retrying.");
                        nextWarning = DateTimeOffset.UtcNow.AddMinutes(5);
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(8), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            foreach (var watch in active.Values) watch.Stop.Cancel();
            try { await Task.WhenAll(active.Values.Select(w => w.Task)).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
            foreach (var watch in active.Values) watch.Stop.Dispose();
        }
    }

    private static async Task WatchAsync(Target target, Action<string, string, WebFault> add, bool announce, CancellationToken ct)
    {
        var label = $"{target.Endpoint.Project}/{target.Endpoint.Environment} pid={target.Pid}";
        try
        {
            if (ct.IsCancellationRequested || Stat(target.Pid).StartTicks != target.StartTicks) return;
            if (announce) Console.WriteLine($"Web diagnostics starting: {label}");
            await WebDiagnostics.ObserveAsync(target.Pid, fault =>
            {
                if (!ct.IsCancellationRequested) add(target.Endpoint.Project, target.Endpoint.Environment, fault);
            }, ct);
        }
        catch (Exception)
        {
            if (announce && !ct.IsCancellationRequested && Directory.Exists($"/proc/{target.Pid}"))
                Console.Error.WriteLine($"Web diagnostics connection failed; retrying: {label}");
        }
        // A live process may reject diagnostics. Revalidate it on a later scan before retrying.
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task<HashSet<Target>> DiscoverAsync(string projects, CancellationToken ct)
    {
        var roots = new Dictionary<int, Endpoint>();
        foreach (var project in new DirectoryInfo(projects).EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (!ValidId(project.Name) || project.LinkTarget != null) continue;
            var state = new DirectoryInfo(Path.Combine(project.FullName, ".factory"));
            if (!state.Exists || state.LinkTarget != null) continue;
            // QA previews are exposed via the dev route while a candidate is being checked.
            await ReadRuntimeAsync(state, project.Name, "state.json", "dev", roots, ct);
            await ReadRuntimeAsync(state, project.Name, "qa-runtime.json", "dev", roots, ct);
            await ReadRuntimeAsync(state, project.Name, "stage-runtime.json", "stage", roots, ct);
            await ReadRuntimeAsync(state, project.Name, "production-runtime.json", "prod", roots, ct);
        }

        var panel = new Endpoint("Factory", "portal", 5097);
        var listeners = ListenerSockets(roots.Values.Select(r => r.Port).Append(panel.Port).ToHashSet());
        var uid = UserId(Environment.ProcessId);
        var found = new HashSet<Target>();
        foreach (var pid in DiagnosticsClient.GetPublishedProcesses().Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (pid <= 1 || pid == Environment.ProcessId) continue;
            try
            {
                var process = Stat(pid);
                if (!roots.TryGetValue(process.Session, out var endpoint))
                {
                    if (new DirectoryInfo($"/proc/{pid}/cwd").LinkTarget != "/opt/softwarefactory/panel") continue;
                    endpoint = panel;
                }
                if (!listeners.TryGetValue(endpoint.Port, out var sockets) || UserId(pid) != uid) continue;
                if (!File.ReadLines($"/proc/{pid}/maps").Any(line =>
                    line.EndsWith("/Microsoft.AspNetCore.Hosting.dll", StringComparison.Ordinal)
                    || line.EndsWith("/Microsoft.AspNetCore.Server.Kestrel.Core.dll", StringComparison.Ordinal))) continue;
                // A dotnet run launcher or test process can load ASP.NET, but does not own the service listener.
                if (new DirectoryInfo($"/proc/{pid}/fd").EnumerateFileSystemInfos()
                    .Any(fd => fd.LinkTarget is { } target && sockets.Contains(target)))
                    found.Add(new(pid, process.StartTicks, endpoint));
            }
            catch (Exception ex) when (Unavailable(ex)) { /* Process exited during discovery. */ }
        }
        return found;
    }

    private static async Task ReadRuntimeAsync(DirectoryInfo state, string project, string file, string environment,
        Dictionary<int, Endpoint> roots, CancellationToken ct)
    {
        var path = Path.Combine(state.FullName, file);
        if (!File.Exists(path)) return;
        try
        {
            using var doc = await Snapshots.OpenAsync(path, ct);
            var row = doc.RootElement;
            if (Id(row, file == "state.json" ? "name" : "project") != project) return;
            var runtime = Field(row, "runtime");
            if (Id(runtime, "status") != "running"
                || Field(runtime, "supervisorProcessId") is not { ValueKind: JsonValueKind.Number } supervisor
                || !supervisor.TryGetInt32(out var pid) || pid <= 1
                || Field(runtime, "supervisorStartedAt") is not { ValueKind: JsonValueKind.String } timestamp
                || !timestamp.TryGetDateTimeOffset(out var started)
                || Field(runtime, "processIds") is not { ValueKind: JsonValueKind.Array } ids
                || Field(runtime, "urls") is not { ValueKind: JsonValueKind.Array } urls
                || ids.GetArrayLength() != urls.GetArrayLength() || ids.GetArrayLength() > 5) return;
            using var host = Process.GetProcessById(pid);
            // Linux boot time and process start ticks have different resolutions.
            if (Math.Abs(host.StartTime.ToUniversalTime().Ticks - started.UtcTicks) > TimeSpan.TicksPerSecond) return;

            // VerificationProcessScope uses setsid for each service. The session ID is the saved
            // PID for the service and its children, including the executable spawned by dotnet run.
            for (var i = 0; i < ids.GetArrayLength(); i++)
            {
                if (ids[i].ValueKind != JsonValueKind.Number || !ids[i].TryGetInt32(out var root) || root <= 1
                    || urls[i].ValueKind != JsonValueKind.String || !Uri.TryCreate(urls[i].GetString(), UriKind.Absolute, out var url)
                    || url.Scheme is not ("http" or "https") || !url.IsLoopback || url.UserInfo.Length != 0) continue;
                var process = Stat(root);
                if (process.Parent == pid && process.Session == root)
                    roots.TryAdd(root, new(project, environment, url.Port));
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { /* Stale runtime or concurrent publication. */ }
    }

    private static bool Unavailable(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException
        or InvalidDataException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception;

    private static string UserId(int pid) => File.ReadLines($"/proc/{pid}/status")
        .First(line => line.StartsWith("Uid:", StringComparison.Ordinal)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[2];

    private static (int Parent, int Session, long StartTicks) Stat(int pid)
    {
        // The name in /proc/pid/stat may itself contain spaces and closing parentheses.
        var text = File.ReadAllText($"/proc/{pid}/stat");
        var fields = text[(text.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20 || !int.TryParse(fields[1], out var parent) || !int.TryParse(fields[3], out var session)
            || !long.TryParse(fields[19], out var ticks)) throw new InvalidDataException();
        return (parent, session, ticks);
    }

    private static Dictionary<int, HashSet<string>> ListenerSockets(HashSet<int> ports)
    {
        var sockets = new Dictionary<int, HashSet<string>>();
        foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            if (!File.Exists(file)) continue;
            foreach (var line in File.ReadLines(file))
            {
                if (!line.Contains(" 0A ", StringComparison.Ordinal)) continue;
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 10 || fields[3] != "0A"
                    || !int.TryParse(fields[1].AsSpan(fields[1].LastIndexOf(':') + 1), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out var port) || !ports.Contains(port)) continue;
                if (!sockets.TryGetValue(port, out var values)) sockets[port] = values = [];
                values.Add($"socket:[{fields[9]}]");
            }
        }
        return sockets;
    }
}
