namespace SoftwareFactory.Core;

internal sealed class GitWorkspace
{
    internal ProjectGit Git { get; }
    internal string Branch { get; }
    internal string BaseCommit { get; }
    internal string Head { get; private set; }
    private readonly string root;
    private readonly string admin;
    private Dictionary<string, string> committed;

    internal GitWorkspace(FactoryStore store, string project, string taskId, string root, Dictionary<string, string> baseline)
    {
        this.root = root;
        Git = new ProjectGit(store, project);
        Branch = BranchName(taskId, root);
        Head = BaseCommit = Git.Synchronize(baseline, project);
        try
        {
            Git.Run("worktree", "add", "--quiet", "-b", Branch, root, Head);
            admin = Validate(Git, root, Branch);
            committed = baseline;
            if (!SameFiles(committed, WorkspaceManager.Hashes(root)))
                throw new IOException("Git worktree checkout differs from the accepted project. Check file names and Git attributes.");
            FactoryStore.AtomicWrite(root + ".baseline.json", Json.Serialize(baseline));
        }
        catch
        {
            try
            {
                if (File.Exists(Path.Combine(root, ".git"))) Remove(store, project, root);
                else Git.Run("update-ref", "-d", "refs/heads/" + Branch, Head);
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Partial worktree cleanup: {0}", ex.Message); }
            throw;
        }
    }

    private static string BranchName(string taskId, string root) =>
        $"factory/{FactoryStore.ValidateId(taskId)}/{FactoryStore.ValidateId(Path.GetFileName(root))}";

    private static string Validate(ProjectGit git, string root, string branch)
    {
        var admin = FactoryStore.SafePath(git.DirectoryPath, "worktrees/" + Path.GetFileName(root));
        var pointer = FactoryStore.SafePath(root, ".git");
        var link = File.ReadAllText(pointer).TrimEnd();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!link.StartsWith("gitdir: ", StringComparison.Ordinal)
            || !Path.GetFullPath(link[8..], root).Equals(admin, comparison)
            || !Path.GetFullPath(File.ReadAllText(FactoryStore.SafePath(admin, "gitdir")).TrimEnd(), admin).Equals(pointer, comparison)
            || !Path.GetFullPath(File.ReadAllText(FactoryStore.SafePath(admin, "commondir")).TrimEnd(), admin).Equals(git.DirectoryPath, comparison)
            || File.ReadAllText(FactoryStore.SafePath(admin, "HEAD")).TrimEnd() != "ref: refs/heads/" + branch)
            throw new InvalidDataException("This worktree is no longer registered on the expected factory branch.");
        return admin;
    }

    internal static bool SameFiles(Dictionary<string, string> first, Dictionary<string, string> second) =>
        first.Count == second.Count && first.All(pair => second.GetValueOrDefault(pair.Key) == pair.Value);

    internal static string Description(WorkItem task, string phase, string? summary)
    {
        static string Clean(string? value, int limit)
        {
            var text = string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("\0", "");
            return text[..Math.Min(text.Length, limit)];
        }
        return $"{task.Id} {phase} — {Clean(task.Title, 140)}\n\nAttempt {task.Attempts:D2}\n{Clean(summary, 1200)}".TrimEnd();
    }

    internal string? Checkpoint(WorkItem task, Dictionary<string, string> files, string phase, string? summary)
    {
        Validate(Git, root, Branch);
        if (SameFiles(committed, files)) return null;
        foreach (var path in files.Keys)
            if (!SourcePolicy.CanVersion(path)) throw new InvalidDataException($"Cannot commit a private or runtime file: {path}");
        var tree = Git.WriteTree(root, files.Keys, admin);
        var id = Git.Commit(tree, Description(task, phase, summary), Head);
        Git.Advance("refs/heads/" + Branch, id, Head);
        committed = files;
        Head = id;
        return id;
    }

    internal void RequireUnchanged()
    {
        if (!SameFiles(committed, WorkspaceManager.Hashes(root)))
            throw new InvalidDataException("Candidate changed after the final agent checkpoint. Repeat QA and review.");
    }

    // A crash can strand valid edits between the agent's last write and its handoff.
    // Preserve those bytes on the previous branch before reapplying them to a newer base.
    internal void SaveInterruptedEdits(WorkItem task, string previousRoot)
    {
        if (!File.Exists(FactoryStore.SafePath(previousRoot, ".git"))) return; // pre-Git attempt
        var branch = BranchName(task.Id, previousRoot);
        var previousAdmin = Validate(Git, previousRoot, branch);
        var reference = "refs/heads/" + branch;
        var parent = Git.Run("rev-parse", "--verify", reference);
        var files = WorkspaceManager.Hashes(previousRoot, SourcePolicy.CanVersion, default);
        var tree = Git.WriteTree(previousRoot, files.Keys, previousAdmin);
        if (Git.Run("rev-parse", parent + "^{tree}") == tree) return;
        var message = $"{task.Id} — recover edits from {Path.GetFileName(previousRoot)} before retry";
        Git.Advance(reference, Git.Commit(tree, message, parent), parent);
    }

    internal void RequireCandidate(FactoryStore store, string project, WorkItem task)
    {
        var expected = FactoryStore.SafePath(store.WorkspacePath(project, task.Id), Path.GetFileName(root));
        if (!expected.Equals(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || BranchName(task.Id, root) != Branch)
            throw new InvalidDataException("This worktree belongs to another task or project.");
        Validate(Git, root, Branch);
        if (Git.Run("rev-parse", "--verify", "refs/heads/" + Branch) != Head)
            throw new InvalidDataException("Unexpected change to the worktree branch. Only the orchestrator may commit.");
    }

    internal static void Remove(FactoryStore store, string project, string root)
    {
        var git = new ProjectGit(store, project);
        var taskId = Directory.GetParent(root)!.Name;
        var branch = BranchName(taskId, root);
        var expected = FactoryStore.SafePath(store.WorkspacePath(project, taskId), Path.GetFileName(root));
        if (!Path.GetFullPath(root).Equals(expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Not a project attempt.");
        Validate(git, root, branch);
        var reference = "refs/heads/" + branch;
        var id = git.Run("rev-parse", "--verify", reference);
        // Keep rejected checkpoints reachable without retaining build output or active branches.
        if (git.Run("merge-base", ProjectGit.Main, id) != id)
            git.Run("update-ref", "refs/factory/archive/" + branch["factory/".Length..], id);
        AttemptCleanup.UnlinkJunctions(root);
        git.Run("worktree", "remove", "--force", "--", root);
        git.Run("update-ref", "-d", reference, id);
    }
}
