namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    private const string PostIntegrationFailure = "Post-integration bookkeeping failed: ";

    // Only explicit retry, under the project lock and after undo recovery. Never run
    // a developer over already integrated files or mark an unchecked attempt as done.
    private async Task RecoverCommittedTasksAsync(ProjectState state, WorkspaceManager workspaces, EventJournal journal, CancellationToken ct)
    {
        if (state.Plan is not { } plan) return;
        var root = store.ProjectPath(state.Name);
        if (File.Exists(FactoryStore.SafePath(root, ".factory/integration.json"))) return;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var tracker = new BugTracker(store, journal);
        foreach (var task in plan.Tasks.Where(t => t.Status == WorkStatus.Failed && t.FailureKind == FailureKind.Infrastructure
                     && t.Attempts > 0 && t.ReworkWorkspace is null && t.Execution.ChangedFiles.Count > 0))
        {
            var knownPostCommitFailure = task.Error?.StartsWith(PostIntegrationFailure, StringComparison.Ordinal) == true;
            if (!knownPostCommitFailure && task.Error != "Access to the path is denied.") continue;
            if (task.DependsOn.Any(id => !plan.Tasks.Any(t => t.Id == id && t.Status == WorkStatus.Done))) continue;
            if (string.IsNullOrWhiteSpace(task.Execution.QaSummary) || string.IsNullOrWhiteSpace(task.Execution.ReviewerSummary)
                || task.Verification.Count == 0) continue;
            var verified = task.Execution.Checks.TakeLast(task.Verification.Count).ToArray();
            if (verified.Length != task.Verification.Count || !verified.Zip(task.Verification).All(pair => pair.First.ExitCode == 0
                    && string.Equals(pair.First.Root, root, pathComparison) && Json.Serialize(pair.First.Command) == Json.Serialize(pair.Second))) continue;
            var lastVerifiedAt = verified.Max(v => v.At);
            var bugs = state.Bugs.Where(b => b.TaskId == task.Id).ToArray();
            if (!knownPostCommitFailure && (bugs.Any(b => b.Status != BugStatus.Resolved)
                || !bugs.Any(b => b.ResolvedAt >= lastVerifiedAt))) continue;
            if (bugs.Any(b => b.Status != BugStatus.Resolved && b.UpdatedAt >= lastVerifiedAt)) continue;
            List<FileChange> changes;
            string attempt;
            WorkspaceSnapshot workspace;
            try
            {
                if (workspaces.FindAttempt(state.Name, task.Id, task.Attempts) is not { } exactAttempt) continue;
                attempt = exactAttempt;
                var taskRoot = store.WorkspacePath(state.Name, task.Id);
                var attemptRoot = FactoryStore.SafePath(taskRoot, attempt);
                var baseline = Json.Parse<Dictionary<string, string>>(File.ReadAllText(FactoryStore.SafePath(taskRoot, attempt + ".baseline.json")));
                workspace = new(attemptRoot, new(baseline, StringComparer.OrdinalIgnoreCase));
                changes = WorkspaceManager.Changes(workspace, task);
                // Concurrent accepted edits can produce a different merged blob than the reviewed worktree.
                if (task.Execution.IntegratedChanges is { } integrated)
                {
                    if (!changes.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                        .SetEquals(integrated.Select(c => c.Path))) continue;
                    changes = integrated;
                }
                if (!task.Execution.ChangedFiles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(changes.Select(c => c.Path))
                    || !MatchesIntegratedFiles()) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
            {
                await journal.AppendAsync("integration.commit-recovery.unavailable", task.Id, "orchestrator", new { error = ex.Message });
                continue;
            }

            await journal.AppendAsync("integration.commit-recovery.started", task.Id, "orchestrator", new { attempt, task.Attempts });
            var checks = new List<VerificationRecord>();
            await VerifyAsync(task.Verification, root, task.Id, journal, ct, checks);
            if (!MatchesIntegratedFiles())
                throw new InvalidOperationException($"Committed source for {task.Id} changed during verification; inspect the accepted files and try again.");
            var previousError = task.Error;
            task.Execution.Checks.AddRange(checks);
            task.Execution.Phase = null;
            task.Status = WorkStatus.Done;
            task.StopTiming(DateTimeOffset.UtcNow);
            task.FailureKind = FailureKind.None;
            task.Error = null;
            await tracker.TransitionAsync(state, task.Id, BugStatus.Resolved);
            store.Save(state);
            await journal.AppendAsync("integration.commit-recovery.completed", task.Id, "orchestrator", new { attempt, previousError, changedFiles = task.Execution.ChangedFiles });
            CleanupAttempt(state.Name, task, workspace, merged: true);
            onActivity?.Invoke($"Recovered committed {task.Id} after successful host verification; no new developer attempt.");

            bool MatchesIntegratedFiles()
            {
                var current = WorkspaceManager.Hashes(root);
                return changes.All(change => current.GetValueOrDefault(change.Path) == change.NewHash);
            }
        }
    }
}
