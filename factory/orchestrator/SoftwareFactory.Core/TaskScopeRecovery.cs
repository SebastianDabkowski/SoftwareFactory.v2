namespace SoftwareFactory.Core;

internal static class TaskScopeRecovery
{
    private const int MaxExtraPaths = 3;

    // Called under the project state gate. Reserve exact existing files before the
    // agent starts, without stealing paths owned by another unfinished task.
    public static List<string> GrantAvailableFiles(ProjectState state, WorkItem task, WorkspaceSnapshot workspace)
    {
        var others = state.Plan!.Tasks.Where(other => other.Id != task.Id && other.Status != WorkStatus.Done).ToArray();
        var granted = workspace.BaseHashes.Keys.Where(path => IsEligibleFile(path) && !Owns(task, path)
            && !others.Any(other => other.OwnedPaths.Any(owned => PlanValidator.PathsOverlap(owned, path))))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        task.OwnedPaths.AddRange(granted);
        task.AutoGrantedPaths.AddRange(granted);
        task.PreGrantedPaths.AddRange(granted);
        return granted;
    }

    private static bool FromCompletedTask(ProjectState state, WorkItem task, string path) => state.Plan!.Tasks.Any(other =>
        other.Id != task.Id && other.Status == WorkStatus.Done && Owns(other, path));

    public static bool FromCompletedTasks(ProjectState state, WorkItem task, TaskScopeRequest request) =>
        request.Paths is { Count: > 0 } && request.Paths.All(path => FromCompletedTask(state, task, path));

    public static bool IsOwnedFile(WorkItem task, string path) => task.ProjectWideAccess ? IsProjectSourcePath(path) : IsEligibleFile(path) && Owns(task, path);
    public static bool CanRecoverFile(ProjectState state, WorkItem task, string path) => task.ProjectWideAccess ? IsProjectSourcePath(path)
        : IsEligibleFile(path) && !state.Plan!.Tasks.Any(other => other.Id != task.Id && other.Status != WorkStatus.Done
            && other.OwnedPaths.Any(owned => PlanValidator.PathsOverlap(owned, path)));

    public static string? ValidateRequest(ProjectState state, WorkItem task, TaskScopeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 4000
            || request.Paths is not { Count: > 0 }
            || request.Paths.Any(path => !IsEligibleFile(path))
            || request.Paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Paths.Count)
            return "Use distinct, safe project file paths and a concrete reason.";
        if (request.BugId is not null && (BugTracker.FindTicket(state, request.BugId) is not { Status: not BugStatus.Resolved } bug
            || bug.TaskId != task.Id))
            return "If supplied, the bug ID must identify an open bug linked to this task.";
        return null;
    }

    public static TaskScopeRequest PreferCompletedPaths(ProjectState state, WorkItem task, TaskScopeRequest request)
    {
        if (request.Paths is not { Count: > 0 }) return request;
        var completed = request.Paths.Where(path => FromCompletedTask(state, task, path)).ToList();
        return completed.Count > 0 && completed.Count < request.Paths.Count ? request with { Paths = completed } : request;
    }

    // Caller holds the state gate. Recheck after Architect approval, before modifying the plan.
    public static string? Rejection(string projectRoot, ProjectState state, WorkItem task, WorkspaceSnapshot workspace,
        TaskScopeRequest request, IReadOnlySet<string> batch, out List<WorkItem> waitForTask)
    {
        waitForTask = [];
        var plan = state.Plan!;
        var invalid = ValidateRequest(state, task, request);
        if (invalid is not null) return invalid;
        if (task.AutoGrantedPaths.Count(path => !task.PreGrantedPaths.Contains(path, StringComparer.OrdinalIgnoreCase) && !FromCompletedTask(state, task, path))
                + request.Paths.Count(path => !FromCompletedTask(state, task, path)) > MaxExtraPaths)
            return "Use distinct paths and a concrete reason; at most three paths may be granted per task.";

        var tasks = plan.Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var ancestors = Ancestors(task);
        // A missing file in the original scope can also block new features and tests, not just bugs.
        foreach (var path in request.Paths)
        {
            if (!IsEligibleFile(path))
                return "Only exact existing project files under src/, tests/ or docs/ are eligible; hidden paths and factory metadata are excluded.";
            string fullPath;
            try { fullPath = FactoryStore.SafePath(projectRoot, path); }
            catch (InvalidDataException) { return $"Unsafe path: {path}"; }
            if (!workspace.BaseHashes.ContainsKey(path) || !File.Exists(fullPath)) return $"Not an existing file in the accepted project snapshot: {path}";
            if (Owns(task, path)) return $"Already within task scope: {path}";
            foreach (var other in plan.Tasks.Where(other => other.Id != task.Id && other.Status != WorkStatus.Done
                && other.OwnedPaths.Any(owned => PlanValidator.PathsOverlap(owned, path))))
            {
                if (batch.Contains(other.Id) || other.Status == WorkStatus.Running || other.ReworkWorkspace is not null || ancestors.Contains(other.Id))
                    return $"{path} overlaps unfinished task {other.Id} that cannot safely follow this task.";
                if (Ancestors(other).Contains(task.Id)) continue; // already ordered
                if (other.Status != WorkStatus.Pending || other.Attempts != 0)
                    return $"{path} overlaps unfinished task {other.Id}, which already has execution history.";
                if (!waitForTask.Contains(other)) waitForTask.Add(other);
            }
        }
        return null;

        HashSet<string> Ancestors(WorkItem item)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(item.DependsOn);
            while (pending.TryPop(out var id))
                if (visited.Add(id)) foreach (var parent in tasks[id].DependsOn) pending.Push(parent);
            return visited;
        }
    }

    private static bool Owns(WorkItem task, string path) => task.OwnedPaths.Any(owned =>
        path.Equals(owned, StringComparison.OrdinalIgnoreCase) || path.StartsWith(owned + "/", StringComparison.OrdinalIgnoreCase));

    private static bool IsProjectSourcePath(string? path) => !string.IsNullOrWhiteSpace(path) && path.Length <= 240
        && !Path.IsPathRooted(path) && !path.Any(ch => char.IsControl(ch) || ch is '\\' or ':')
        && path.Split('/').All(part => part is not ("" or "." or "..") && part == part.Trim())
        && !path.Split('/').Any(part => part.Equals(".factory", StringComparison.OrdinalIgnoreCase) || part.Equals(".git", StringComparison.OrdinalIgnoreCase))
        && !FactoryMetadata.IsSprintCommunicationPath(path);

    private static bool IsEligibleFile(string? path) => !string.IsNullOrWhiteSpace(path) && path.Length <= 240
        && !path.Any(ch => char.IsControl(ch) || ch is '\\' or ':') && PlanValidator.IsTaskPath(path)
        && path.Split('/').All(part => !part.StartsWith('.') && !part.EndsWith('.') && part == part.Trim());
}
