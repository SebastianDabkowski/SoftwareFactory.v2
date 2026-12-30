using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

public sealed record WorkspaceSnapshot(string Root, Dictionary<string, string> BaseHashes, string? ReworkFrom = null)
{
    internal GitWorkspace? Git { get; init; }
    internal string? GitMerge { get; set; }
    internal List<FileChange>? IntegratedChanges { get; set; }
    public List<string> RefreshPaths { get; } = [];
    internal bool RejectedReferences { get; init; }
}
internal sealed class ConcurrentEditException(string path) : Exception(
    $"Integration conflict: a parallel task changed {path}. Reapply this task to the latest accepted source and preserve the other task's changes.");
public sealed class UnownedPathException(string taskId, string path) : InvalidOperationException($"{taskId} changed unowned path: {path}")
{
    public string Path { get; } = path;
}
public sealed record FileChange(string Path, string? OriginalHash, string? NewHash);
internal sealed record CandidateScope(List<FileChange> Changes, int SourceFiles, int BrowserDataFiles);
public sealed record IntegrationBackup(string TaskId, Dictionary<string, string?> OriginalFiles, string? PreviousMain = null, string? Merge = null);

public sealed class WorkspaceManager(FactoryStore store)
{
    internal const string BrowserDataDirectory = "tests/browser/.e2e-data";
    private static bool IsBrowserDataFile(string path) =>
        path.StartsWith(BrowserDataDirectory + "/", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules", "dist", "build", ".git", ".factory", ".pi", "coverage", ".next",
          "App_Data", ".artifacts", "test-results", "playwright-report" };

    public WorkspaceSnapshot Create(string project, WorkItem task, string? reworkFrom = null,
        IReadOnlyDictionary<string, string?>? acceptedChanges = null)
        => CreateSnapshot(project, task, reworkFrom, acceptedChanges, null, false);

    internal WorkspaceSnapshot CreateForInspection(string project, WorkItem task)
        => CreateSnapshot(project, task, null, null, null, true);

    // Let the Architect inspect exactly what a retry would restore, including later,
    // non-conflicting accepted changes, without creating a real task attempt.
    internal WorkspaceSnapshot InspectRetry(string project, WorkItem task)
        => CreateSnapshot(project, task, task.ReworkWorkspace ?? throw new InvalidDataException("Missing retry workspace."), null, null, true);

    public static bool IsReworkConflict(WorkItem task) =>
        !string.IsNullOrWhiteSpace(task.ReworkWorkspace) && task.Error is { } error
        && Regex.IsMatch(error, @"\ARework conflict: \S(?:[^\r\n]*\S)? changed in the accepted project\. Inspect the rejected workspace before retrying\.\z",
            RegexOptions.NonBacktracking);

    internal WorkspaceSnapshot Reconcile(ProjectState state, WorkItem task, bool reviewOnly,
        IReadOnlyDictionary<string, string?>? acceptedChanges = null)
        => CreateSnapshot(state.Name, task, task.ReworkWorkspace, acceptedChanges, state, reviewOnly);

    private WorkspaceSnapshot CreateSnapshot(string project, WorkItem task, string? reworkFrom,
        IReadOnlyDictionary<string, string?>? acceptedChanges, ProjectState? reconciliation, bool reviewOnly)
    {
        var targetTask = reviewOnly && reworkFrom is not null ? "self-fix-review" : task.Id;
        var root = FactoryStore.SafePath(store.WorkspacePath(project, targetTask), $"attempt-{task.Attempts:D2}-{Guid.NewGuid():N}");
        var source = store.ProjectPath(project);
        var baseline = Hashes(source, SourcePolicy.CanVersion, default);
        GitWorkspace? git = null;
        if (reviewOnly)
        {
            Directory.CreateDirectory(root);
            foreach (var path in baseline.Keys)
            {
                var destination = FactoryStore.SafePath(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(FactoryStore.SafePath(source, path), destination);
            }
            FactoryStore.AtomicWrite(root + ".baseline.json", Json.Serialize(baseline));
        }
        else
        {
            if (File.Exists(FactoryStore.SafePath(source, ".factory/integration.json")))
                throw new IOException("Unrecovered integration transaction.");
            Directory.CreateDirectory(Path.GetDirectoryName(root)!);
            git = new GitWorkspace(store, project, task.Id, root, baseline);
        }
        var snapshot = new WorkspaceSnapshot(root, baseline, reworkFrom) { RejectedReferences = reconciliation is not null, Git = git };
        if (reworkFrom is not null)
        {
            FactoryStore.ValidateId(reworkFrom);
            var taskRoot = store.WorkspacePath(project, task.Id);
            var previousRoot = FactoryStore.SafePath(taskRoot, reworkFrom);
            var previousBaseline = Json.Parse<Dictionary<string, string>>(File.ReadAllText(FactoryStore.SafePath(taskRoot, reworkFrom + ".baseline.json")));
            var previous = new WorkspaceSnapshot(previousRoot, new(previousBaseline, StringComparer.OrdinalIgnoreCase));
            var changes = Changes(previous, task); // reject unowned changes, including changed metadata
            var history = reconciliation is null ? null : AcceptedReworkChanges(reconciliation, task);
            foreach (var change in changes)
            {
                var current = baseline.GetValueOrDefault(change.Path);
                if (current == change.OriginalHash) continue;
                // Manual edits and mismatched baselines still block replay.
                var acceptedNow = acceptedChanges is not null && acceptedChanges.TryGetValue(change.Path, out var accepted) && accepted == current;
                var acceptedEarlier = history is not null && history.TryGetValue(change.Path, out var recorded)
                    && recorded.OriginalHash == change.OriginalHash && recorded.NewHash == current;
                if (!acceptedNow && !acceptedEarlier)
                    throw new InvalidOperationException($"Rework conflict: {change.Path} changed in the accepted project. Inspect the rejected workspace before retrying.");
                snapshot.RefreshPaths.Add(change.Path);
            }
            if (changes.Count > 0) git?.SaveInterruptedEdits(task, previousRoot);
            foreach (var change in changes)
            {
                if (snapshot.RefreshPaths.Contains(change.Path))
                {
                    if (reconciliation is not null && change.NewHash is not null)
                    {
                        // Reference only. This ignored directory is never integrated or used as source.
                        var reference = FactoryStore.SafePath(root, $".artifacts/rejected-source/{change.Path}.txt");
                        Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
                        File.Copy(FactoryStore.SafePath(previousRoot, change.Path), reference);
                    }
                    continue;
                }
                var target = FactoryStore.SafePath(root, change.Path);
                if (change.NewHash is null) File.Delete(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(FactoryStore.SafePath(previousRoot, change.Path), target, overwrite: true);
                }
            }
        }
        return snapshot;
    }

    // Only the orchestrator's most recent integration of a path can confirm the accepted bytes.
    // A task name, a permission to edit, or an agent's own description is not proof of integration.
    private Dictionary<string, FileChange> AcceptedReworkChanges(ProjectState state, WorkItem task)
    {
        var result = new Dictionary<string, FileChange>(StringComparer.Ordinal);
        var completed = state.Plan!.Tasks.Where(t => t.Id != task.Id && t.Status == WorkStatus.Done)
            .ToDictionary(t => t.Id, StringComparer.Ordinal);
        var path = FactoryStore.SafePath(store.HistoryPath(state.Name), "events.jsonl");
        if (!File.Exists(path)) return result;
        foreach (var line in File.ReadLines(path))
        {
            if (!line.Contains("\"task.done\"", StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            if (row.GetProperty("kind").GetString() != "task.done" || row.GetProperty("agent").GetString() != "orchestrator") continue;
            var id = row.GetProperty("taskId").GetString();
            if (!row.GetProperty("data").TryGetProperty("changedFiles", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind == JsonValueKind.String) { result.Remove(file.GetString()!); continue; }
                var change = file.Deserialize<FileChange>(Json.Options);
                if (change?.Path is null) continue;
                result.Remove(change.Path);
                if (id is not null && completed.TryGetValue(id, out var owner) && owner.Execution.ChangedFiles.Contains(change.Path)
                    && file.TryGetProperty("originalHash", out _) && file.TryGetProperty("newHash", out _))
                    result[change.Path] = change;
            }
        }
        return result;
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
        var changes = UnvalidatedChanges(workspace, Hashes(workspace.Root));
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

    public static Dictionary<string, string> Hashes(string root) => Hashes(root, null, default);

    public static Dictionary<string, string> Hashes(string root, Func<string, bool>? include, CancellationToken ct)
        => Hashes(root, include, ct, legacyBrowserData: false);

    // Historical digests included browser data. Only the read-only compatibility check opts in.
    internal static Dictionary<string, string> Hashes(string root, Func<string, bool>? include, CancellationToken ct, bool legacyBrowserData)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Walk(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (include != null && !include(relative)) continue;
                _ = FactoryStore.SafePath(root, relative);
                if (FactoryMetadata.IsSprintCommunicationPath(relative) || Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                if (Directory.Exists(entry))
                {
                    if (!legacyBrowserData && relative.Equals(BrowserDataDirectory, StringComparison.OrdinalIgnoreCase)) continue;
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
        => ValidatedChanges(workspace, task, Hashes(workspace.Root), completedTasks);

    internal static CandidateScope InspectCandidate(WorkspaceSnapshot workspace, WorkItem task, CancellationToken ct)
    {
        var current = Hashes(workspace.Root, null, ct);
        var changes = ValidatedChanges(workspace, task, current);
        return new(changes, current.Count, current.Keys.Count(IsBrowserDataFile));
    }

    private static List<FileChange> ValidatedChanges(WorkspaceSnapshot workspace, WorkItem task,
        Dictionary<string, string> current, IEnumerable<WorkItem>? completedTasks = null)
    {
        var changes = UnvalidatedChanges(workspace, current);
        var completedOwners = (completedTasks ?? []).Where(t => t.Status == WorkStatus.Done).ToList();
        foreach (var change in changes)
            if (!OwnsChange(task, change.Path) && !completedOwners.Any(owner => OwnsChange(owner, change.Path)))
                throw new UnownedPathException(task.Id, change.Path);
        return changes;
    }

    private static bool OwnsChange(WorkItem owner, string path)
    {
        if (path.Equals(DesignStage.Path, StringComparison.OrdinalIgnoreCase) || path.Equals(FitnessPolicy.ReportPath, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DomainGlossary.ReportPath, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("docs/quality/", StringComparison.OrdinalIgnoreCase)) return false;
        if (owner.ProjectWideAccess) return true;
        var hiddenBrowserFile = path.StartsWith("tests/browser/", StringComparison.OrdinalIgnoreCase)
            && path.Split('/').Skip(2).Any(part => part.StartsWith('.'))
            && owner.PreGrantedPaths.Contains("tests/browser", StringComparer.OrdinalIgnoreCase);
        return owner.OwnedPaths.Any(p => (!hiddenBrowserFile || !p.Equals("tests/browser", StringComparison.OrdinalIgnoreCase))
            && (path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)));
    }

    private static List<FileChange> UnvalidatedChanges(WorkspaceSnapshot workspace, Dictionary<string, string> current)
    {
        return workspace.BaseHashes.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase)
            // Old snapshots may predate runtime-artifact exclusions. Never interpret those
            // files as source deletions or resurrect local databases during rework.
            .Where(path => !path.Equals(".git", StringComparison.OrdinalIgnoreCase) && !FactoryMetadata.IsSprintCommunicationPath(path) && !path.Split('/').SkipLast(1).Any(IgnoredDirectories.Contains)
                && !IsBrowserDataFile(path)
                && !path.StartsWith("docs/tasks/", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith("docs/sprints/", StringComparison.OrdinalIgnoreCase))
            .Select(path => new FileChange(path, workspace.BaseHashes.GetValueOrDefault(path), current.GetValueOrDefault(path)))
            .Where(c => c.OriginalHash != c.NewHash).ToList();
    }

    internal static string? Checkpoint(WorkspaceSnapshot workspace, WorkItem task, string phase, string? summary,
        IEnumerable<WorkItem>? completedTasks = null)
    {
        var changes = Changes(workspace, task, completedTasks);
        var files = new Dictionary<string, string>(workspace.BaseHashes, StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
            if (change.NewHash == null) files.Remove(change.Path);
            else files[change.Path] = change.NewHash;
        return workspace.Git?.Checkpoint(task, files, phase, summary);
    }

    public async Task IntegrateAsync(string project, WorkItem task, WorkspaceSnapshot workspace,
        Func<Task> verifyAndSave, CancellationToken ct, IEnumerable<WorkItem>? completedTasks = null,
        Dictionary<string, string?>? acceptedChanges = null, bool deferCleanup = false)
    {
        ct.ThrowIfCancellationRequested();
        var changes = Changes(workspace, task, completedTasks);
        if (changes.Count == 0) throw new InvalidOperationException($"{task.Id} produced no source changes.");
        var candidate = workspace.Git ?? throw new InvalidOperationException("Integration requires a managed Git worktree.");
        var git = candidate.Git;
        var root = store.ProjectPath(project);
        var transactionPath = FactoryStore.SafePath(root, ".factory/integration.json");
        if (File.Exists(transactionPath)) throw new IOException("Unrecovered integration transaction.");
        candidate.RequireCandidate(store, project, task);
        if (!deferCleanup) Checkpoint(workspace, task, "Implementation", task.Execution.DeveloperSummary ?? task.Description, completedTasks);
        candidate.RequireUnchanged();
        var current = Hashes(root, SourcePolicy.CanVersion, ct);
        var overlapping = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            var hash = current.GetValueOrDefault(change.Path);
            if (hash == change.OriginalHash) continue;
            // Only a proven integration by another task may be merged automatically.
            if (acceptedChanges == null || !acceptedChanges.TryGetValue(change.Path, out var accepted) || accepted != hash)
                throw new InvalidOperationException($"Integration conflict: {change.Path}; canonical project changed since snapshot.");
            overlapping.Add(change.Path);
        }
        // Avoid re-indexing the entire canonical project in the common, uncontended case.
        // update-ref also checks this exact parent when publishing the verified result.
        var previous = GitWorkspace.SameFiles(current, workspace.BaseHashes)
            && git.Run("rev-parse", "--verify", ProjectGit.Main) == candidate.BaseCommit
            ? candidate.BaseCommit : git.Synchronize(current, project);
        var tree = git.MergeTree(previous, candidate.Head, overlapping.FirstOrDefault());
        var merge = git.Commit(tree, GitWorkspace.Description(task, "Merge", task.Execution.ReviewerSummary), previous, candidate.Head);
        var backup = new IntegrationBackup(task.Id, changes.ToDictionary(c => c.Path,
            c => !current.ContainsKey(c.Path) ? null : Convert.ToBase64String(File.ReadAllBytes(FactoryStore.SafePath(root, c.Path)))),
            previous, merge);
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
                    if (overlapping.Contains(change.Path)) File.WriteAllBytes(target, git.Blob(tree, change.Path));
                    else File.Copy(FactoryStore.SafePath(workspace.Root, change.Path), target, overwrite: true);
                }
            }
            var integrated = Hashes(root, SourcePolicy.CanVersion, ct);
            if (git.WriteTree(root, integrated.Keys) != tree)
                throw new InvalidDataException("Integrated files differ from the scoped Git merge.");
            workspace.IntegratedChanges = changes.Select(c => new FileChange(c.Path, current.GetValueOrDefault(c.Path),
                integrated.GetValueOrDefault(c.Path))).ToList();
            workspace.GitMerge = merge;
            await verifyAndSave();
            var verified = Hashes(root, SourcePolicy.CanVersion, ct);
            if (!GitWorkspace.SameFiles(integrated, verified))
                throw new InvalidDataException("Verification changed the merged source.");
            git.Advance(ProjectGit.Main, merge, previous);
            File.Delete(transactionPath);
        }
        catch
        {
            workspace.GitMerge = null;
            workspace.IntegratedChanges = null;
            RollBack(project, backup);
            File.Delete(transactionPath);
            throw;
        }
        if (acceptedChanges is not null)
            foreach (var change in workspace.IntegratedChanges) acceptedChanges[change.Path] = change.NewHash;
        if (!deferCleanup)
            new AttemptCleanup(store).RemoveAttempt(project, task.Id, Path.GetFileName(workspace.Root));
    }

    private void RollBack(string project, IntegrationBackup backup)
    {
        if (backup.PreviousMain is not null && backup.Merge is not null)
        {
            var git = new ProjectGit(store, project);
            var head = git.Run("rev-parse", "--verify", ProjectGit.Main);
            if (head == backup.Merge) git.Advance(ProjectGit.Main, backup.PreviousMain, backup.Merge);
            else if (head != backup.PreviousMain) throw new IOException("Cannot roll back an unexpected Git main revision.");
        }
        Restore(store.ProjectPath(project), backup);
    }

    public string? Recover(string project)
    {
        var root = store.ProjectPath(project);
        var transactionPath = FactoryStore.SafePath(root, ".factory/integration.json");
        if (!File.Exists(transactionPath)) return null;
        var backup = Json.Parse<IntegrationBackup>(File.ReadAllText(transactionPath));
        RollBack(project, backup);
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
