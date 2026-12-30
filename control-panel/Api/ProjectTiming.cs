using System.Text.Json;
using System.Text.Json.Serialization;
using SoftwareFactory.Core;

internal sealed record TaskSession(string TaskId, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, long DurationMs);
internal sealed record TaskTiming(long? ActiveMs, long? LimitMs, long? TransportMs, long? BreakMs, bool Partial,
    DateTimeOffset? RunningAt, DateTimeOffset? WaitingUntil, bool WaitingForTransport,
    [property: JsonIgnore] DateTimeOffset StartedAt, [property: JsonIgnore] DateTimeOffset? EndedAt,
    [property: JsonIgnore] TaskSession? Latest);
internal sealed record ProjectTiming(DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, long? ProjectMs, long? SessionMs,
    long? TaskMs, int TaskCount, int TotalTasks, int SessionCount, int AttemptCount, int RunningCount, bool Partial, TaskSession[] Sessions,
    [property: JsonIgnore] IReadOnlyDictionary<string, TaskTiming> ByTask);

// Task state retains only the latest session. The usage journal is already read
// incrementally, so pair older attempts here without rereading the event file.
internal sealed class ProjectTimingJournal
{
    private sealed record Attempt(DateTimeOffset Start, DateTimeOffset? End, string? Sprint);
    private sealed record Pause(DateTimeOffset Start, DateTimeOffset Until, bool Transport, string? Invocation, string? WaitId);
    private readonly Dictionary<string, List<Pause>> _pauses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Attempt>> _byTask = new(StringComparer.Ordinal);
    private readonly HashSet<string> _incompleteTasks = new(StringComparer.Ordinal);

    public void ObserveWait(string kind, string id, string? invocation, string? timestamp, JsonElement data)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (!DateTimeOffset.TryParse(timestamp, out var at)) { _incompleteTasks.Add(id); return; }
        if (!_pauses.TryGetValue(id, out var list)) _pauses[id] = list = [];
        string? Value(string key) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        var waitId = Value("waitId");
        if (kind is "agent.usage_limit.resumed" or "agent.transport.resumed")
        {
            // A manual wake only shortens the pause with that ID, never a later rejection.
            var i = list.FindLastIndex(p => p.Invocation == invocation && p.WaitId == waitId &&
                p.Transport == (kind == "agent.transport.resumed") && p.Start <= at);
            if (i >= 0 && at < list[i].Until) list[i] = list[i] with { Until = at };
            return;
        }
        if (AgentActivity.RetryAt(data, at) is not { } until) { _incompleteTasks.Add(id); return; }
        // Historical engines emit retryAt but no wake event. Clip these intervals to the actual attempt below.
        list.Add(new(at, until, kind == "agent.transport.retry" || Value("reason") == "providerOverloaded", invocation, waitId));
    }

    public void Observe(string kind, string id, string? sprint, string? timestamp)
    {
        if (!DateTimeOffset.TryParse(timestamp, out var at)) { _incompleteTasks.Add(id); return; }
        if (kind == "sprint.interrupted")
        {
            foreach (var list in _byTask.Values)
                if (list.LastOrDefault() is { End: null } open && open.Sprint == sprint && at >= open.Start)
                    list[^1] = open with { End = at };
            return;
        }
        if (string.IsNullOrEmpty(id)) return;
        if (!_byTask.TryGetValue(id, out var attempts)) _byTask[id] = attempts = [];
        var last = attempts.LastOrDefault();
        if (kind == "task.started")
        {
            if (last?.Start == at) return;
            if (last is { End: null }) _incompleteTasks.Add(id);
            attempts.Add(new(at, null, sprint));
        }
        else if (last is { End: null } && last.Sprint == sprint && at >= last.Start)
            attempts[^1] = last with { End = at };
        else if (last?.End != at) _incompleteTasks.Add(id);
    }

    public ProjectTiming Summarize(ProjectState state, DateTimeOffset now, bool partial)
    {
        partial |= _incompleteTasks.Count > 0;
        var byTask = new Dictionary<string, TaskTiming>(StringComparer.Ordinal);
        var tasks = new Dictionary<string, WorkItem>(StringComparer.Ordinal);
        foreach (var task in state.Plan?.Tasks ?? []) tasks[task.Id] = task;
        foreach (var archived in state.RetiredTasks) tasks.TryAdd(archived.Task.Id, archived.Task);
        var sessions = new List<TaskSession>();
        DateTimeOffset? first = null, last = null;
        long? taskMs = null;
        var started = 0;
        var attemptCount = 0;
        var running = 0;
        var ids = tasks.Keys.Union(_byTask.Keys, StringComparer.Ordinal).ToArray();
        foreach (var id in ids)
        {
            var task = tasks.GetValueOrDefault(id);
            var attempts = _byTask.GetValueOrDefault(id) ?? [];
            var live = state.Status == ProjectStatus.Running && task is { Status: WorkStatus.Running, EndTask: null, SessionEnd: null };
            var taskStart = task?.StartTask;
            var taskEnd = task?.EndTask;
            var sessionStart = task?.SessionStart;
            var sessionEnd = task?.SessionEnd ?? taskEnd;
            var countBefore = sessions.Count;
            // Token or timing gaps elsewhere in a project do not invalidate this task's paired sessions.
            var incomplete = _incompleteTasks.Contains(id);

            void AddSession(DateTimeOffset from, DateTimeOffset? until)
            {
                if (taskStart is null || from < taskStart) taskStart = from;
                if ((until is null && !live) || (until ?? now) < from) { incomplete = partial = true; return; }
                if (until is not null && (taskEnd is null || until > taskEnd)) taskEnd = until;
                sessions.Add(new(id, from, until, Milliseconds(from, until ?? now)));
            }

            // The host timestamps the state just before appending each journal event.
            // Prefer those exact endpoints when both sources cover the same attempt.
            foreach (var attempt in attempts)
            {
                if (sessionStart is { } current && (attempt.Start >= current || attempt.End > current))
                {
                    if (sessionEnd is null && !live) sessionEnd = attempt.End;
                    continue;
                }
                if (attempt.End is null && (attempt != attempts[^1] || sessionStart is not null))
                { incomplete = partial = true; continue; }
                AddSession(attempt.Start, attempt.End ?? task?.EndTask);
            }
            if (sessionStart is { } start) AddSession(start, sessionEnd);
            else if (attempts.Count == 0 && taskStart is { } only && task?.Attempts <= 1)
                AddSession(only, taskEnd);
            var measured = sessions.Count - countBefore;
            var expected = Math.Max(measured, Math.Max(attempts.Count, task?.Attempts ?? 0));
            attemptCount += expected;
            if (task?.Status == WorkStatus.Done && taskStart is null) partial = true;
            if (taskStart is not { } begin) continue;
            started++;
            if (first is null || begin < first) first = begin;
            if (live) { taskEnd = now; running++; }
            byTask[id] = Measure(id, sessions.GetRange(countBefore, measured), begin, taskEnd, live, now, incomplete || measured < expected);
            if (taskEnd is not { } end || end < begin) { partial = true; continue; }
            if (last is null || end > last) last = end;
            taskMs = (taskMs ?? 0) + Milliseconds(begin, end);
        }
        return new(first, running > 0 ? null : last,
            first is not null && last is not null ? Milliseconds(first.Value, last.Value) : null,
            sessions.Count == 0 ? null : sessions.Sum(s => s.DurationMs), taskMs, started, ids.Length,
            sessions.Count, attemptCount, running, partial || sessions.Count < attemptCount,
            sessions.OrderByDescending(s => s.StartedAt).ThenBy(s => s.TaskId, StringComparer.Ordinal).ToArray(), byTask);
    }

    private TaskTiming Measure(string id, List<TaskSession> sessions, DateTimeOffset start, DateTimeOffset? end, bool live,
        DateTimeOffset now, bool partial)
    {
        if (sessions.Count == 0) return new(null, null, null, null, true, null, null, false, start, end, null);
        var pauses = _pauses.GetValueOrDefault(id) ?? [];
        long work = 0, limits = 0, transport = 0;
        DateTimeOffset? waitingUntil = null;
        var waitingForTransport = false;
        var previous = start;
        foreach (var session in sessions)
        {
            var stop = session.EndedAt ?? now;
            if (session.StartedAt < previous) partial = true;
            var cursor = session.StartedAt > previous ? session.StartedAt : previous;
            if (stop < cursor) continue;
            // Count a pause only in the session that started it, and count overlapping reports once.
            foreach (var pause in pauses)
            {
                if (pause.Start < session.StartedAt || pause.Start > stop || pause.Until <= cursor) continue;
                if (pause.Start > cursor) { work += (pause.Start - cursor).Ticks; cursor = pause.Start; }
                var until = pause.Until < stop ? pause.Until : stop;
                if (pause.Transport) transport += (until - cursor).Ticks;
                else limits += (until - cursor).Ticks;
                cursor = until;
                if (session.EndedAt is null && pause.Until > now)
                {
                    waitingUntil = pause.Until;
                    waitingForTransport = pause.Transport;
                }
            }
            work += (stop - cursor).Ticks;
            previous = stop;
        }
        var breaks = end is null || partial ? (long?)null : Math.Max(0, (end.Value - start).Ticks - work - limits - transport);
        const long ms = TimeSpan.TicksPerMillisecond;
        return new(work / ms, limits / ms, transport / ms, breaks / ms, partial, live ? now : null,
            waitingUntil, waitingForTransport, start, live ? null : end, sessions[^1]);
    }

    private static long Milliseconds(DateTimeOffset from, DateTimeOffset to) => (to - from).Ticks / TimeSpan.TicksPerMillisecond;
}
