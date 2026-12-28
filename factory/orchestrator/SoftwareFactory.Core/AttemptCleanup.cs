using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

// The caller holds the project lock. Never let a cleanup error roll back an accepted task.
public sealed partial class AttemptCleanup(FactoryStore store)
{
    private static readonly EnumerationOptions PlainEntries = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [GeneratedRegex(@"\Aattempt-([0-9]{2,10})-[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptName();

    public sealed record Stage(string Id, int Attempts, bool Done, string? Checkpoint);

    public static IEnumerable<Stage> Stages(ProjectState state)
    {
        var stages = new List<Stage>
        {
            new("business", state.Business.Attempts, state.Business.Status == WorkStatus.Done, null),
            new("deployment", state.Deployment.Attempts, state.Deployment.Status == WorkStatus.Done, state.Deployment.ReworkWorkspace),
            // Planning never restores a workspace. Keep any attempt for a sprint not yet recorded.
            new("sprint-planning", state.Sprints.Select(s => s.Number).DefaultIfEmpty(0).Max(), true, null)
        };
        var retired = state.RetiredTasks.Select(t => t.Task.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        stages.AddRange((state.Plan?.Tasks ?? []).Select(t =>
            new Stage(FactoryStore.ValidateId(t.Id), t.Attempts, t.Status == WorkStatus.Done, t.ReworkWorkspace)));
        // A retired or ambiguous id (including collisions with a virtual stage) is never safe.
        return stages.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1 && !retired.Contains(g.Key)).Select(g => g.Single());
    }

    public IEnumerable<(string Name, int Number)> Attempts(string project, string taskId)
    {
        var taskRoot = store.WorkspacePath(project, taskId);
        if (!Directory.Exists(taskRoot)) yield break;
        var root = new DirectoryInfo(FactoryStore.SafePath(taskRoot, "."));
        var baselines = root.EnumerateFiles("*.baseline.json", PlainEntries).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var directory in root.EnumerateDirectories("attempt-*", PlainEntries).OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            var number = Number(directory.Name);
            if (number >= 1 && baselines.Contains(directory.Name + ".baseline.json")) yield return (directory.Name, number);
        }
    }

    public List<string> AfterMerge(string project, WorkItem task, WorkspaceSnapshot workspace)
    {
        List<string> warnings = [];
        try
        {
            var current = ValidateSnapshot(project, task, workspace);
            var stage = Stages(store.Load(project)).SingleOrDefault(s => s.Id == task.Id);
            if (stage is not { Done: true } || stage.Attempts != task.Attempts) return warnings;

            foreach (var (name, number) in Attempts(project, task.Id).ToArray())
            {
                if ((name != current && number >= stage.Attempts) || name.Equals(stage.Checkpoint, StringComparison.OrdinalIgnoreCase)) continue;
                try { RemoveAttempt(project, task.Id, name); }
                catch (Exception ex) { warnings.Add($"{task.Id}/{name}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { warnings.Add($"{task.Id}: {ex.Message}"); }
        return warnings;
    }

    // Called after the agent and QA preview have stopped. Keep source, logs, Git and
    // the baseline for diagnostics and replay of failed/superseded attempts.
    public List<string> PruneArtifacts(string project, WorkItem task, WorkspaceSnapshot workspace)
    {
        List<string> warnings = [];
        try
        {
            ValidateSnapshot(project, task, workspace);
            Prune(workspace.Root);
        }
        catch (Exception ex) { warnings.Add($"{task.Id}: {ex.Message}"); }
        return warnings;

        void Prune(string directory)
        {
            foreach (var child in new DirectoryInfo(directory).EnumerateDirectories("*", PlainEntries))
            {
                if (child.Name.StartsWith('.')) continue;
                if (child.Name is "bin" or "obj" or "node_modules")
                {
                    try { DeleteTree(FactoryStore.SafePath(directory, child.Name)); }
                    catch (Exception ex) { warnings.Add($"{child.FullName}: {ex.Message}"); }
                }
                else Prune(child.FullName);
            }
        }
    }

    // Shared by automatic cleanup and the operator-confirmed historical cleanup.
    // Resolve the target from identifiers, never from a path supplied by an agent.
    public void RemoveAttempt(string project, string taskId, string attemptName)
    {
        var root = ResolveAttempt(project, taskId, attemptName);
        var git = FactoryStore.SafePath(root, ".git");
        if (Directory.Exists(git)) throw new InvalidDataException("Refusing to delete an independent Git repository.");
        var registration = FactoryStore.SafePath(store.ProjectPath(project), ".factory/source.git/worktrees/" + attemptName);
        var linked = File.Exists(git);
        if (linked != Directory.Exists(registration))
            throw new InvalidDataException("Refusing to delete an unregistered or incomplete Git worktree.");
        if (linked) GitWorkspace.Remove(store, project, root);
        if (Directory.Exists(root)) DeleteTree(root);
        File.Delete(root + ".baseline.json");
    }

    private string ValidateSnapshot(string project, WorkItem task, WorkspaceSnapshot workspace)
    {
        var name = Path.GetFileName(workspace.Root);
        if (Number(name) != task.Attempts || !ResolveAttempt(project, task.Id, name).Equals(workspace.Root, PathComparison))
            throw new InvalidDataException("Attempt does not belong to this task.");
        return name;
    }

    private string ResolveAttempt(string project, string taskId, string name)
    {
        if (Number(name) < 0) throw new InvalidDataException("Unknown attempt name.");
        if (Path.Exists(FactoryStore.SafePath(store.ProjectPath(project), ".factory/integration.json")))
            throw new InvalidOperationException("Integration must finish before cleanup.");
        var taskRoot = store.WorkspacePath(project, taskId);
        var root = FactoryStore.SafePath(taskRoot, name);
        if (!Directory.Exists(root) || !File.Exists(FactoryStore.SafePath(taskRoot, name + ".baseline.json")))
            throw new InvalidDataException("Missing attempt directory or baseline.");
        return root;
    }

    private static int Number(string name)
    {
        var match = AttemptName().Match(name);
        return match.Success && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : -1;
    }

    internal static void UnlinkJunctions(string root)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Windows recursive deletion can try to detach junctions as volume mounts.
        // Unlink nested directory reparse points first, without visiting their targets.
        var links = new FileSystemEnumerable<string>(root, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = true })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) != 0,
            ShouldRecursePredicate = (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0
        };
        foreach (var link in links.ToArray()) Directory.Delete(link, recursive: false);
    }

    public static void DeleteTree(string root)
    {
        UnlinkJunctions(root);
        if (OperatingSystem.IsWindows())
        {
            // Git marks loose objects read-only. Only clear those bits in a detached
            // project tree, without following reparse points to another directory.
            var entries = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true, IgnoreInaccessible = false };
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", entries))
                if (file.IsReadOnly && file.FullName.Contains(@"\.factory\source.git\objects\", StringComparison.OrdinalIgnoreCase))
                    file.IsReadOnly = false;
        }
        Directory.Delete(root, recursive: true); // .NET does not recurse through reparse points.
    }
}
