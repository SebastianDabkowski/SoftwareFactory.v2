using SoftwareFactory.Core;

internal sealed record TaskSession(string TaskId, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, long DurationMs);
internal sealed record ProjectTiming(DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, long? ProjectMs, long? SessionMs,
    long? TaskMs, int TaskCount, int TotalTasks, int SessionCount, int AttemptCount, int RunningCount, bool Partial, TaskSession[] Sessions);

// Task state retains only the latest session. The usage journal is already read
// incrementally, so pair older attempts here without rereading the event file.
internal sealed class ProjectTimingJournal
{
    private sealed record Attempt(DateTimeOffset Start, DateTimeOffset? End, string? Sprint);
    private readonly Dictionary<string, List<Attempt>> _byTask = new(StringComparer.Ordinal);
    private bool _partial;

    public void Observe(string kind, string id, string? sprint, string? timestamp)
    {
        if (!DateTimeOffset.TryParse(timestamp, out var at)) { _partial = true; return; }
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
            if (last is { End: null }) _partial = true;
            attempts.Add(new(at, null, sprint));
        }
        else if (last is { End: null } && last.Sprint == sprint && at >= last.Start)
            attempts[^1] = last with { End = at };
        else if (last?.End != at) _partial = true;
    }

    public ProjectTiming Summarize(ProjectState state, DateTimeOffset now, bool partial)
    {
        partial |= _partial;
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

            void AddSession(DateTimeOffset from, DateTimeOffset? until)
            {
                if (taskStart is null || from < taskStart) taskStart = from;
                if ((until is null && !live) || (until ?? now) < from) { partial = true; return; }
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
                { partial = true; continue; }
                AddSession(attempt.Start, attempt.End ?? task?.EndTask);
            }
            if (sessionStart is { } start) AddSession(start, sessionEnd);
            else if (attempts.Count == 0 && taskStart is { } only && task?.Attempts <= 1)
                AddSession(only, taskEnd);
            var measured = sessions.Count - countBefore;
            attemptCount += Math.Max(measured, Math.Max(attempts.Count, task?.Attempts ?? 0));
            if (task?.Status == WorkStatus.Done && taskStart is null) partial = true;
            if (taskStart is not { } begin) continue;
            started++;
            if (first is null || begin < first) first = begin;
            if (live) { taskEnd = now; running++; }
            if (taskEnd is not { } end || end < begin) { partial = true; continue; }
            if (last is null || end > last) last = end;
            taskMs = (taskMs ?? 0) + Milliseconds(begin, end);
        }
        return new(first, running > 0 ? null : last,
            first is not null && last is not null ? Milliseconds(first.Value, last.Value) : null,
            sessions.Count == 0 ? null : sessions.Sum(s => s.DurationMs), taskMs, started, ids.Length,
            sessions.Count, attemptCount, running, partial || sessions.Count < attemptCount,
            sessions.OrderByDescending(s => s.StartedAt).ThenBy(s => s.TaskId, StringComparer.Ordinal).ToArray());
    }

    private static long Milliseconds(DateTimeOffset from, DateTimeOffset to) => (to - from).Ticks / TimeSpan.TicksPerMillisecond;
}
