using System.Text;
using System.Text.Json;

namespace SoftwareFactory.Core;

/// <summary>Caller must hold the exclusive project lock.</summary>
public static class InterruptedRunRecovery
{
    public static async Task<bool> MarkAsync(FactoryStore store, ProjectState state, EventJournal journal)
    {
        var running = (state.Plan?.Tasks ?? []).Where(t => t.Status == WorkStatus.Running).ToArray();
        var manager = new WorkspaceManager(store);
        var tracker = new BugTracker(store, journal);
        var safe = !File.Exists(FactoryStore.SafePath(store.ProjectPath(state.Name), ".factory/integration.json"))
            && state.Deployment.Status != WorkStatus.Running && running.Length > 0;
        var errors = new List<string>();
        DateTimeOffset? last = null;
        foreach (var task in running)
        {
            string? taskError = null;
            var at = LastActivity(store, state.Name, task.Id, state.ActiveSprintId) ?? task.SessionStart ?? state.UpdatedAt;
            if (task.SessionStart is { } start && at < start) at = start;
            if (at > DateTimeOffset.UtcNow) at = DateTimeOffset.UtcNow;
            last = last is null || at > last ? at : last;
            try { task.ReworkWorkspace = manager.FindSafeInterruptedAttempt(state, task); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or JsonException)
            {
                safe = false;
                taskError = ex.Message;
                errors.Add($"{task.Id}: {taskError}");
            }
            task.Status = WorkStatus.Failed;
            task.StopTiming(at);
            task.Execution.Phase = null;
            task.FailureKind = FailureKind.Interrupted;
            task.Error = "Interrupted execution. " + (taskError ?? "The last workspace was checked for safe recovery.");
            await tracker.TransitionAsync(state, task.Id, BugStatus.Open, at);
        }
        if (state.Deployment.Status == WorkStatus.Running)
        {
            state.Deployment.Status = WorkStatus.Failed;
            state.Deployment.FailureKind = FailureKind.Interrupted;
            state.Deployment.Error = "Interrupted deployment; inspect the saved workspace before retrying.";
            await tracker.TransitionAsync(state, "deployment", BugStatus.Open, last ?? state.UpdatedAt);
        }
        foreach (var sprint in state.Sprints.Where(s => s.Status == SprintStatus.Running))
        {
            SprintPlanner.Finish(state, sprint, SprintStatus.Interrupted, "The factory process stopped before the sprint finished.");
            sprint.FinishedAt = last ?? state.UpdatedAt;
        }
        state.ActiveSprintId = null;
        state.Status = ProjectStatus.Blocked;
        state.Error = safe ? "Przerwany sprint — przygotowano bezpieczne wznowienie." : "Przerwany sprint wymaga sprawdzenia: " + (errors.Count > 0 ? string.Join("; ", errors) : "nie można automatycznie odtworzyć etapu lub transakcji.");
        state.AutoResumePending = safe;
        store.Save(state);
        await journal.AppendAsync("sprint.interrupted", "sprint", "orchestrator", new { safe, errors, stoppedAt = last });
        return safe;
    }

    private static DateTimeOffset? LastActivity(FactoryStore store, string project, string taskId, string? sprintId)
    {
        var path = FactoryStore.SafePath(store.HistoryPath(project), "events.jsonl");
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var offset = Math.Max(0, file.Length - 8 * 1024 * 1024);
        file.Position = offset;
        using var reader = new StreamReader(file, Encoding.UTF8);
        if (offset > 0) reader.ReadLine();
        DateTimeOffset? last = null;
        while (reader.ReadLine() is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (!row.TryGetProperty("taskId", out var task) || task.GetString() != taskId) continue;
                if (sprintId is not null && (!row.TryGetProperty("sprintId", out var sprint) || sprint.GetString() != sprintId)) continue;
                if (row.TryGetProperty("at", out var stamp) && stamp.TryGetDateTimeOffset(out var at) && (last is null || at > last)) last = at;
            }
            catch (JsonException) { }
        }
        return last;
    }
}
