using System.Text.Json;
using SoftwareFactory.Core;

internal sealed record ActivitySnapshot(DateTimeOffset SampledAt, IReadOnlyList<ProjectActivity> Projects,
    IReadOnlyList<string> Unavailable, IReadOnlyDictionary<string, ProjectProgress>? Progress = null);
internal sealed record ProjectActivity(string Project, DateTimeOffset? LastAt, IReadOnlyList<AgentWait> Waits,
    IReadOnlyList<Invocation> Active);
internal sealed record AgentWait(string Id, string Role, string? TaskId, string? SprintId, string Reason,
    DateTimeOffset At, DateTimeOffset RetryAt, int Retry, int MaxRetries, string? WaitId = null);

internal static class AgentActivity
{
    private static readonly HashSet<string> Roles = Enum.GetNames<AgentRole>().Select(x => x.ToLowerInvariant()).ToHashSet();

    internal static string? UsageWaitId(string? value) =>
        value is { Length: 32 } && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty ? id.ToString("N") : null;

    internal static async Task<ActivitySnapshot> ReadAsync(FactoryStore store, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var options = Json.Parse<FactoryOptions>(await File.ReadAllTextAsync(FactoryStore.SafePath(store.Root, "factory.json"), ct));
        var projects = new List<ProjectActivity>();
        var progress = new Dictionary<string, ProjectProgress>(StringComparer.Ordinal);
        var unavailable = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(FactoryStore.SafePath(store.Root, "projects")).Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            try
            {
                FactoryStore.ValidateId(name);
                if (!File.Exists(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/state.json"))) continue;
                progress[name] = ProjectBoard.Progress(store, store.Load(name));
                if (await ReadProjectAsync(store, name, now, options, ct) is { } project) projects.Add(project);
            }
            catch (ArgumentException) { /* Not a factory project identifier. */ }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                unavailable.Add(name);
            }
        }
        return new(now, projects, unavailable, progress);
    }

    internal static string LockState(FactoryStore store, string project)
    {
        var path = FactoryStore.SafePath(store.Root, $"projects/{FactoryStore.ValidateId(project)}/.factory/project.lock");
        try
        {
            // Match FactoryStore's exclusive share lock without ever creating or writing the file.
            using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "free";
        }
        catch (FileNotFoundException) { return "free"; }
        catch (DirectoryNotFoundException) { return "free"; }
        catch (UnauthorizedAccessException) { return "unknown"; }
        catch (IOException) { return "held"; }
    }

    internal static async Task<ProjectActivity?> ReadProjectAsync(FactoryStore store, string project, DateTimeOffset now,
        FactoryOptions options, CancellationToken ct)
    {
        if (LockState(store, project) != "held") return null;
        var tail = await JournalTail.ReadAsync(store, project, 4 * 1024 * 1024, ct);
        var activity = Parse(project, tail.Rows, now, options, ct);
        return LockState(store, project) == "held" ? activity : null;
    }

    internal static ProjectActivity Parse(string project, IEnumerable<string> rows, DateTimeOffset now,
        FactoryOptions options, CancellationToken ct = default)
    {
        var active = new Dictionary<string, Invocation>(StringComparer.Ordinal);
        var waiting = new Dictionary<string, AgentWait>(StringComparer.Ordinal);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var settled = new HashSet<string>(StringComparer.Ordinal);
        string? run = null;
        DateTimeOffset? lastAt = null;
        foreach (var line in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(line);
                var ev = doc.RootElement;
                if (Id(ev, "runId") is not { } current || Text(ev, "kind") is not { } kind ||
                    Timestamp(ev, "at") is not { } at) continue;
                if (run != current)
                {
                    run = current;
                    active.Clear();
                    waiting.Clear();
                    closed.Clear();
                    settled.Clear();
                }
                lastAt = at;
                if (kind is "run.finished" or "run.failed" or "start.failed" or "sprint.completed" or "sprint.blocked"
                    or "sprint.interrupted" or "sprint.needsrework" or "sprint.limit_reached")
                {
                    foreach (var key in active.Keys.Concat(waiting.Keys).Concat(settled)) closed.Add(key);
                    active.Clear();
                    waiting.Clear();
                    settled.Clear();
                    continue;
                }
                if (kind is "logs.analysis.completed" or "logs.analysis.failed")
                {
                    foreach (var key in active.Values.Where(x => x.Role == "loganalyst").Select(x => x.Id)
                        .Concat(waiting.Values.Where(x => x.Role == "loganalyst").Select(x => x.Id)).ToArray())
                    {
                        active.Remove(key);
                        waiting.Remove(key);
                        closed.Add(key);
                    }
                    continue;
                }
                if (Id(ev, "invocationId") is not { } id || closed.Contains(id)) continue;
                var data = Field(ev, "data");
                // Pi settles a single turn before deciding to retry in the SAME invocation.
                // Only the coordinator's response or error retires that invocation for good.
                if (kind is "agent.response" or "agent.error" || kind == "pi.event" && Text(data, "type") == "agent_settled")
                {
                    active.Remove(id);
                    waiting.Remove(id);
                    if (kind == "pi.event") settled.Add(id);
                    else closed.Add(id);
                    continue;
                }
                var role = Text(ev, "agent")?.ToLowerInvariant();
                if (role == null || !Roles.Contains(role)) continue;
                var task = Id(ev, "taskId");
                var sprint = Id(ev, "sprintId");
                if (kind is "agent.usage_limit.retry" or "agent.rate_limit.retry" or "agent.transport.retry")
                {
                    if (RetryAt(data, at) is not { } due) continue;
                    active.Remove(id);
                    settled.Remove(id);
                    var usage = kind == "agent.usage_limit.retry";
                    var reason = usage ? "usageLimit" : kind == "agent.transport.retry" ? "transport"
                        : Text(data, "reason") == "providerOverloaded" ? "providerOverloaded" : "rateLimit";
                    waiting[id] = new(id, role, task, sprint, reason, at, due,
                        Count(data, "retry") ?? 1, Count(data, "maxRetries") ?? (usage ? 1 : 3),
                        usage ? UsageWaitId(Text(data, "waitId")) : null);
                    continue;
                }
                // A single invocation may encounter the limit again after a manual retry.
                if (kind == "agent.usage_limit.resumed" && waiting.TryGetValue(id, out var currentWait) &&
                    (currentWait.Reason != "usageLimit" || currentWait.WaitId is not null &&
                        UsageWaitId(Text(data, "waitId")) != currentWait.WaitId)) continue;
                if (kind == "agent.transport.resumed" && waiting.TryGetValue(id, out var currentTransport) &&
                    currentTransport.Reason != "transport") continue;
                var retry = kind is "agent.output_limit.retry" or "agent.response.retry" or "agent.usage_limit.resumed"
                    or "agent.transport.resumed";
                if (retry) settled.Remove(id);
                if (settled.Contains(id) || !retry && kind is not ("agent.prompt" or "agent.request" or "pi.event" or "pi.stderr" or "token.usage"))
                    continue;
                // Stderr can be written by a live, sleeping Pi process without any work resuming.
                if (kind == "pi.stderr" && waiting.ContainsKey(id)) continue;
                waiting.Remove(id);
                active[id] = active.TryGetValue(id, out var previous) ? previous with { LastAt = at } :
                    new(id, role, project, task, sprint, retry || kind is "agent.prompt" or "agent.request" ? at : null, at);
            }
            catch (JsonException) { /* Skip malformed rows, never return journal text. */ }
        }

        TimeSpan Timeout(string role) => TimeSpan.FromSeconds(10d +
            (role == "loganalyst" ? options.LogAnalysisTimeoutSeconds : options.AgentTimeoutSeconds));
        // RetryAfterAsync pauses the agent timeout. A passed deadline alone is not
        // proof of resumed work. Keep it visible until fresh evidence or timeout.
        return new(project, lastAt,
            waiting.Values.Where(w => now - w.RetryAt <= Timeout(w.Role)).OrderBy(w => w.RetryAt).ToArray(),
            active.Values.Where(a => now - (a.StartedAt ?? a.LastAt) <= Timeout(a.Role)).OrderByDescending(a => a.LastAt).ToArray());
    }

    private static JsonElement Field(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string? Id(JsonElement node, string key) =>
        Text(node, key) is { Length: > 0 and <= 64 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;

    private static DateTimeOffset? Timestamp(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.String } value && value.TryGetDateTimeOffset(out var at) ? at : null;

    private static int? Count(JsonElement data, string key) =>
        Field(data, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count > 0 ? count : null;

    internal static DateTimeOffset? RetryAt(JsonElement data, DateTimeOffset at)
    {
        if (Timestamp(data, "retryAt") is { } explicitAt && explicitAt >= at && explicitAt - at <= TimeSpan.FromDays(1))
            return explicitAt;
        if (Field(data, "delaySeconds") is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetDouble(out var seconds) && seconds is >= 0 and <= 86400 &&
            (DateTimeOffset.MaxValue - at).TotalSeconds >= seconds)
            return at.AddSeconds(seconds);
        return null;
    }
}
