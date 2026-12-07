using System.Security.Cryptography;

namespace SoftwareFactory.Core;

public sealed record WorkspaceSnapshot(string Root, Dictionary<string, string> BaseHashes, string? ReworkFrom = null);
public sealed class UnownedPathException(string taskId, string path) : InvalidOperationException($"{taskId} changed unowned path: {path}")
{
    public string Path { get; } = path;
}
public sealed record FileChange(string Path, string? OriginalHash, string? NewHash);
public sealed record IntegrationBackup(string TaskId, Dictionary<string, string?> OriginalFiles);

public sealed class WorkspaceManager(FactoryStore store)
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules", "dist", "build", ".git", ".factory", ".pi", "coverage", ".next",
          "App_Data", ".artifacts", "test-results", "playwright-report" };

    public WorkspaceSnapshot Create(string project, WorkItem task, string? reworkFrom = null)
    {
        var root = FactoryStore.SafePath(store.WorkspacePath(project, task.Id), $"attempt-{task.Attempts:D2}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var source = store.ProjectPath(project);
        var baseline = Hashes(source);
        foreach (var path in baseline.Keys)
        {
            var destination = FactoryStore.SafePath(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(FactoryStore.SafePath(source, path), destination);
        }
        FactoryStore.AtomicWrite(Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + ".baseline.json"), Json.Serialize(baseline));
        if (reworkFrom is not null)
        {
            FactoryStore.ValidateId(reworkFrom);
            var taskRoot = store.WorkspacePath(project, task.Id);
            var previousRoot = FactoryStore.SafePath(taskRoot, reworkFrom);
            var previousBaseline = Json.Parse<Dictionary<string, string>>(File.ReadAllText(FactoryStore.SafePath(taskRoot, reworkFrom + ".baseline.json")));
            var previous = new WorkspaceSnapshot(previousRoot, new(previousBaseline, StringComparer.OrdinalIgnoreCase));
            var changes = Changes(previous, task); // reject unowned changes, including changed metadata
            foreach (var change in changes)
                if (baseline.GetValueOrDefault(change.Path) != change.OriginalHash)
                    throw new InvalidOperationException($"Rework conflict: {change.Path} changed in the accepted project. Inspect the rejected workspace before retrying.");
            foreach (var change in changes)
            {
                var target = FactoryStore.SafePath(root, change.Path);
                if (change.NewHash is null) File.Delete(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(FactoryStore.SafePath(previousRoot, change.Path), target, overwrite: true);
                }
            }
        }
        return new WorkspaceSnapshot(root, baseline, reworkFrom);
    }

    // Compatibility for QA failures saved before checkpoint fields were introduced.
    public string? FindRejectedAttempt(string project, WorkItem task)
    {
        if (task.Attempts < 1 || !SprintPlanner.IsQualityFailure(task)) return null;
        return FindAttempt(project, task.Id, task.Attempts);
    }

    // Exact attempt only; explicit legacy deployment retry is allowed to inspect this checkpoint.
    public string? FindAttempt(string project, string taskId, int attempt)
    {
        var taskRoot = store.WorkspacePath(project, taskId);
        if (!Directory.Exists(taskRoot)) return null;
        var candidates = Directory.EnumerateDirectories(taskRoot, $"attempt-{attempt:D2}-*")
            .Where(p => File.Exists(p + ".baseline.json")).Select(Path.GetFileName).ToArray();
        if (candidates.Length > 1) throw new IOException($"Ambiguous previous attempt for {taskId}; inspect workspace history.");
        return candidates.SingleOrDefault();
    }

    public string? FindSafeInterruptedAttempt(ProjectState state, WorkItem task)
    {
        var project = state.Name;
        var attempt = FindAttempt(project, task.Id, task.Attempts)
            ?? throw new IOException($"Missing workspace for interrupted {task.Id} attempt {task.Attempts}.");
        var taskRoot = store.WorkspacePath(project, task.Id);
        var baseline = Json.Parse<Dictionary<string, string>>(File.ReadAllText(FactoryStore.SafePath(taskRoot, attempt + ".baseline.json")));
        var workspace = new WorkspaceSnapshot(FactoryStore.SafePath(taskRoot, attempt), new(baseline, StringComparer.OrdinalIgnoreCase));
        if (OperatingSystem.IsLinux())
        {
            var prefix = Path.TrimEndingDirectorySeparator(workspace.Root) + Path.DirectorySeparatorChar;
            foreach (var proc in Directory.EnumerateDirectories("/proc").Where(path => int.TryParse(Path.GetFileName(path), out _)))
            {
                try
                {
                    var cwd = Directory.ResolveLinkTarget(Path.Combine(proc, "cwd"), true)?.FullName;
                    if (cwd is not null && (cwd == workspace.Root || cwd.StartsWith(prefix, StringComparison.Ordinal)))
                        throw new InvalidOperationException($"A process is still using the interrupted workspace for {task.Id}.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        var changes = UnvalidatedChanges(workspace);
        var current = Hashes(store.ProjectPath(project));
        foreach (var change in changes)
            if (current.GetValueOrDefault(change.Path) != change.OriginalHash)
                throw new InvalidOperationException($"Rework conflict: {change.Path} changed in the accepted project. Inspect the interrupted workspace before retrying.");
        var additional = changes.Where(change => !OwnsChange(task, change.Path)).Select(change => change.Path).ToList();
        foreach (var path in additional)
            if (!TaskScopeRecovery.CanRecoverFile(state, task, path)) throw new UnownedPathException(task.Id, path);
        task.OwnedPaths.AddRange(additional);
        task.AutoGrantedPaths.AddRange(additional);
        task.PreGrantedPaths.AddRange(additional);
        return changes.Count == 0 ? null : attempt;
    }

    public static Dictionary<string, string> Hashes(string root)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Walk(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                _ = FactoryStore.SafePath(root, relative);
                if (FactoryMetadata.IsSprintCommunicationPath(relative)) continue;
                if (Directory.Exists(entry))
                {
                    if (!IgnoredDirectories.Contains(Path.GetFileName(entry)) && relative is not ("docs/tasks" or "docs/sprints")) Walk(entry);
                }
                else
                {
                    if (new FileInfo(entry).Length > 32 * 1024 * 1024) throw new IOException($"Source file too large: {relative}");
                    using var stream = File.OpenRead(entry);
                    if (!result.TryAdd(relative, Convert.ToHexString(SHA256.HashData(stream))))
                        throw new IOException($"Case-ambiguous source path: {relative}");
                    if (result.Count > 20000) throw new IOException("Project has more than 20,000 source files.");
                }
            }
        }
        Walk(root);
        return result;
    }

    public static List<FileChange> Changes(WorkspaceSnapshot workspace, WorkItem task, IEnumerable<WorkItem>? completedTasks = null)
    {
        var changes = UnvalidatedChanges(workspace);
        var completedOwners = (completedTasks ?? []).Where(t => t.Status == WorkStatus.Done).ToList();
        foreach (var change in changes)
            if (!OwnsChange(task, change.Path) && !completedOwners.Any(owner => OwnsChange(owner, change.Path)))
                throw new UnownedPathException(task.Id, change.Path);
        return changes;
    }

    private static bool OwnsChange(WorkItem owner, string path)
    {
        if (owner.ProjectWideAccess) return true;
        var hiddenBrowserFile = path.StartsWith("tests/browser/", StringComparison.OrdinalIgnoreCase)
            && path.Split('/').Skip(2).Any(part => part.StartsWith('.'))
            && owner.PreGrantedPaths.Contains("tests/browser", StringComparer.OrdinalIgnoreCase);
        return owner.OwnedPaths.Any(p => (!hiddenBrowserFile || !p.Equals("tests/browser", StringComparison.OrdinalIgnoreCase))
            && (path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)));
    }

    private static List<FileChange> UnvalidatedChanges(WorkspaceSnapshot workspace)
    {
        var current = Hashes(workspace.Root);
        return workspace.BaseHashes.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase)
            // Old snapshots may predate runtime-artifact exclusions. Never interpret those
            // files as source deletions or resurrect local databases during rework.
            .Where(path => !FactoryMetadata.IsSprintCommunicationPath(path) && !path.Split('/').SkipLast(1).Any(IgnoredDirectories.Contains)
                && !path.StartsWith("docs/tasks/", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith("docs/sprints/", StringComparison.OrdinalIgnoreCase))
            .Select(path => new FileChange(path, workspace.BaseHashes.GetValueOrDefault(path), current.GetValueOrDefault(path)))
            .Where(c => c.OriginalHash != c.NewHash).ToList();
    }

    public async Task IntegrateAsync(string project, WorkItem task, WorkspaceSnapshot workspace,
        Func<Task> verifyAndSave, CancellationToken ct, IEnumerable<WorkItem>? completedTasks = null)
    {
        var changes = Changes(workspace, task, completedTasks);
        if (changes.Count == 0) throw new InvalidOperationException($"{task.Id} produced no source changes.");
        var root = store.ProjectPath(project);
        var current = Hashes(root);
        foreach (var change in changes)
            if (current.GetValueOrDefault(change.Path) != change.OriginalHash)
                throw new InvalidOperationException($"Integration conflict: {change.Path}; canonical project changed since snapshot.");
        // A durable undo record supports recovery after a crash, before another run starts.
        var backup = new IntegrationBackup(task.Id, changes.ToDictionary(c => c.Path,
            c => c.OriginalHash is null ? null : Convert.ToBase64String(File.ReadAllBytes(FactoryStore.SafePath(root, c.Path)))));
        var transactionPath = FactoryStore.SafePath(root, ".factory/integration.json");
        if (File.Exists(transactionPath)) throw new IOException("Unrecovered integration transaction.");
        FactoryStore.AtomicWrite(transactionPath, Json.Serialize(backup));
        try
        {
            foreach (var change in changes)
            {
                ct.ThrowIfCancellationRequested();
                var target = FactoryStore.SafePath(root, change.Path);
                if (change.NewHash is null) File.Delete(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(FactoryStore.SafePath(workspace.Root, change.Path), target, overwrite: true);
                }
            }
            await verifyAndSave();
            File.Delete(transactionPath);
        }
        catch
        {
            Restore(root, backup);
            File.Delete(transactionPath);
            throw;
        }
    }

    public string? Recover(string project)
    {
        var root = store.ProjectPath(project);
        var transactionPath = FactoryStore.SafePath(root, ".factory/integration.json");
        if (!File.Exists(transactionPath)) return null;
        var backup = Json.Parse<IntegrationBackup>(File.ReadAllText(transactionPath));
        Restore(root, backup);
        // Caller first persists the recovered task state, then removes the undo record.
        return backup.TaskId;
    }

    public void FinishRecovery(string project) => File.Delete(FactoryStore.SafePath(store.ProjectPath(project), ".factory/integration.json"));

    private static void Restore(string root, IntegrationBackup backup)
    {
        foreach (var (path, content) in backup.OriginalFiles)
        {
            var target = FactoryStore.SafePath(root, path);
            if (content is null) File.Delete(target);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, Convert.FromBase64String(content));
            }
        }
    }
}
