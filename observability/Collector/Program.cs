using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Npgsql;
using static JournalReader;

if (args is ["--test"]) { await ObserverChecks.RunAsync(); return; }
var root = Path.GetFullPath(Environment.GetEnvironmentVariable("FACTORY_ROOT") ?? throw new InvalidOperationException("Set FACTORY_ROOT."));
var projects = Path.Combine(root, "projects");
var selfFix = Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATE") ?? "/var/lib/softwarefactory-self-fix";
var credentials = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY") ?? throw new InvalidOperationException("Missing credentials directory.");
var settings = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = 55437, Database = "factory_observations", Username = "sf_ingest",
    Password = File.ReadAllText(Path.Combine(credentials, "ingest")).Trim(),
    SslMode = SslMode.Disable, MaxPoolSize = 2, ApplicationName = "FactoryObserver", Timeout = 5, CommandTimeout = 30
};
using var stop = new CancellationTokenSource();
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Cancel(); });
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var ct = stop.Token;
await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
var readers = new Dictionary<string, JournalReader>(StringComparer.Ordinal);
var sampler = new HostSampler();
var nextSample = DateTimeOffset.MinValue;
var nextCleanup = DateTimeOffset.MinValue;
var nextProject = DateTimeOffset.MinValue;
var errors = 0;
var once = args is ["--once"];
var httpLog = Environment.GetEnvironmentVariable("FACTORY_HTTP_LOG");
var queue = Channel.CreateBounded<ExceptionRow>(new BoundedChannelOptions(4096) { SingleReader = true });
var pending = new List<ExceptionRow>();
int dropped = 0;
var supervisor = once ? Task.CompletedTask : new WebSupervisor().RunAsync(projects, (project, environment, fault) =>
{
    if (!queue.Writer.TryWrite(new(Guid.NewGuid().ToString("N"), fault.At, project, environment,
        fault.TraceId, fault.ExceptionType, fault.Frame, fault.Method, fault.Handled)))
        Interlocked.Increment(ref dropped);
}, ct);
while (!ct.IsCancellationRequested)
{
    try
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var batch = new Batch();
        var snapshots = new List<ProjectSample>();
        var reportHost = now >= nextSample;
        var reportProjects = now >= nextProject;
        var cleanup = now >= nextCleanup;
        var active = new HashSet<string>();
        foreach (var directory in Directory.EnumerateDirectories(projects))
        {
            var name = Path.GetFileName(directory);
            if (!ValidId(name)) continue;
            var state = Path.Combine(directory, ".factory");
            var history = Path.Combine(state, "history");
            var file = Path.Combine(history, "events.jsonl");
            var statePath = Path.Combine(state, "state.json");
            try
            {
                if (new DirectoryInfo(directory).LinkTarget != null || new DirectoryInfo(state).LinkTarget != null
                    || new DirectoryInfo(history).LinkTarget != null || new FileInfo(file).LinkTarget != null)
                    throw new InvalidDataException("Links not supported.");
                if (!File.Exists(statePath)) continue;
                active.Add(name);
                if (!readers.TryGetValue(name, out var reader))
                {
                    await using var cmd = new NpgsqlCommand("SELECT position_bytes,fingerprint FROM sf_cursor WHERE project=$1", connection);
                    cmd.Parameters.AddWithValue(name);
                    await using var result = await cmd.ExecuteReaderAsync(ct);
                    Cursor? previous = await result.ReadAsync(ct) ? new(name, result.GetInt64(0), result.GetString(1)) : null;
                    readers[name] = reader = new(name, previous);
                }
                var before = batch.Errors;
                await reader.ReadAsync(file, batch, ct);
                if (reportProjects)
                {
                    var sample = await Snapshots.ProjectAsync(statePath, name, now, ct);
                    snapshots.Add(sample with { SourceOk = before == batch.Errors });
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                readers.Remove(name);
                batch.Errors++;
                Console.Error.WriteLine($"Project {name}: {ex.GetType().Name}");
                if (reportProjects) snapshots.Add(new(now, name, "stale", null, 0, 0, 0, 0, false));
            }
        }
        foreach (var old in readers.Keys.Except(active).ToArray()) readers.Remove(old);
        List<RequestRow> requests = [];
        if (!string.IsNullOrEmpty(httpLog))
        {
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT position_bytes,fingerprint FROM sf_cursor WHERE project=$1", connection);
                cmd.Parameters.AddWithValue(HttpJournal.Key);
                await using var result = await cmd.ExecuteReaderAsync(ct);
                Cursor? previous = await result.ReadAsync(ct) ? new(HttpJournal.Key, result.GetInt64(0), result.GetString(1)) : null;
                requests = await HttpJournal.ReadAsync(httpLog, previous, active, batch, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                batch.Errors++;
                Console.Error.WriteLine($"HTTP log: {ex.GetType().Name}");
            }
        }
        while (pending.Count < 512 && queue.Reader.TryRead(out var fault)) pending.Add(fault);
        batch.CatchingUp |= queue.Reader.TryPeek(out _);
        batch.Errors += Interlocked.Exchange(ref dropped, 0);
        string? phase = null;
        if (reportHost)
        {
            try { phase = await Snapshots.SelfFixAsync(selfFix, now, batch, ct); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { batch.Errors++; Console.Error.WriteLine($"Self Fix: {ex.GetType().Name}"); }
        }
        var host = reportHost ? await sampler.ReadAsync(root, ct) : null;
        errors += batch.Errors;
        await using var tx = await connection.BeginTransactionAsync(ct);
        // All table names below are constants. Steps, usage and offsets commit together.
        async Task Save<T>(string table, List<T> rows, string conflict = "DO NOTHING")
        {
            if (rows.Count == 0) return;
            var sql = $"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(NULL::{table}, $1::jsonb) ON CONFLICT {conflict}";
            await using var cmd = new NpgsqlCommand(sql, connection, tx);
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(rows, json));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await Save("sf_steps", batch.Steps);
        await Save("sf_usage", batch.Usage);
        await Save("sf_projects", snapshots);
        await Save("sf_http", requests);
        await Save("sf_exceptions", pending);
        await Save("sf_cursor", batch.Cursors.Select(c => new { c.Project, PositionBytes = c.Position, c.Fingerprint }).ToList(),
            "(project) DO UPDATE SET position_bytes=excluded.position_bytes, fingerprint=excluded.fingerprint");
        if (host != null)
            await Save("sf_host", new[] { new { At = now, host.Cpu, host.Ram, host.Disk, host.AvailableGb,
                host.PanelUp, host.RouterUp, host.PanelMs, host.RouterMs, host.Load1, ReadErrors = errors, SelfFix = phase } }.ToList());
        if (cleanup)
        {
            foreach (var table in new[] { "sf_steps", "sf_usage", "sf_host", "sf_projects", "sf_exceptions", "sf_http" })
            {
                var days = table == "sf_http" ? 7 : 30;
                await using var prune = new NpgsqlCommand($"DELETE FROM {table} WHERE at < now() - interval '{days} days'", connection, tx);
                await prune.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
        pending.Clear();
        if (reportHost)
        {
            Console.WriteLine($"Projects={active.Count} ReadErrors={errors} CatchingUp={batch.CatchingUp}");
            errors = 0;
            nextSample = now.AddSeconds(30);
        }
        if (reportProjects) nextProject = now.AddMinutes(1);
        if (cleanup) nextCleanup = now.AddHours(1);
        if (once && !batch.CatchingUp) break;
        await Task.Delay(batch.CatchingUp ? 100 : 5000, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
    catch (Exception ex) when (ex is NpgsqlException or IOException or UnauthorizedAccessException or TimeoutException)
    {
        readers.Clear(); // Reload only committed byte positions on the next attempt.
        errors++;
        Console.Error.WriteLine($"Observer unavailable: {ex.GetType().Name} {(ex as PostgresException)?.SqlState}");
        if (once) { Environment.ExitCode = 1; break; }
        try { await Task.Delay(10000, ct); } catch (OperationCanceledException) { break; }
    }
}
await supervisor;

internal sealed record ExceptionRow(string Id, DateTimeOffset At, string Project, string Environment,
    string? TraceId, string ExceptionType, string? Frame, string? Method, bool Handled);
