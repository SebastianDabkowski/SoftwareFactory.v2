using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using SoftwareFactory.Core;

internal sealed class WorkspaceCleanup(FactoryStore store, ILogger<WorkspaceCleanup> log, ProjectDiskUsage disk)
{
    private static readonly EnumerationOptions PlainTree = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false, RecurseSubdirectories = true };
    private readonly AttemptCleanup cleanup = new(store);

    public CleanupPreview Preview(string project, CancellationToken ct)
    {
        using var projectLock = Acquire(project);
        var plan = BuildPlan(project);
        long bytes = 0;
        foreach (var item in plan.Removable)
        {
            ct.ThrowIfCancellationRequested();
            var directory = FactoryStore.SafePath(store.Root, item.Relative);
            bytes += EstimateBytes(directory, ct) + new FileInfo(directory + ".baseline.json").Length;
        }
        return new(plan.Id, plan.Removable.Count, plan.Retained, bytes);
    }

    public CleanupResult Clean(string project, string previewId)
    {
        using var projectLock = Acquire(project);
        var plan = BuildPlan(project);
        if (plan.Id != previewId) throw new CleanupConflict("Lista prób się zmieniła. Otwórz podgląd ponownie.");
        var deleted = 0;
        var failures = 0;
        foreach (var item in plan.Removable)
        {
            try
            {
                cleanup.RemoveAttempt(project, item.TaskId, item.Name);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                failures++;
                log.LogWarning(ex, "Could not fully remove historical workspace {Workspace}", item.Relative);
            }
        }
        disk.Forget(project);
        log.LogInformation("Workspace cleanup for {Project}: {Deleted} removed, {Failures} incomplete", project, deleted, failures);
        return new(deleted, failures);
    }

    private FileStream Acquire(string project)
    {
        if (!File.Exists(FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/state.json")))
            throw new FileNotFoundException("Project does not exist.");
        _ = FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/project.lock");
        try { return store.LockProject(project); }
        catch (IOException) { throw new CleanupConflict("Projekt jest zajęty. Poczekaj na zakończenie operacji lub zatrzymaj aplikację."); }
    }

    private Plan BuildPlan(string project)
    {
        var state = store.Load(project);
        if (Path.Exists(FactoryStore.SafePath(store.Root, $"projects/{project}/.factory/integration.json")))
            throw new CleanupConflict("Projekt ma przerwaną integrację. Najpierw wznów projekt, aby fabryka odzyskała jego stan.");

        var removable = new List<Attempt>();
        var retained = 0;
        foreach (var stage in AttemptCleanup.Stages(state).OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            var attempts = cleanup.Attempts(project, stage.Id).ToArray();
            // Preserve the exact checkpoint and the newest attempt for unfinished work, even if
            // the saved attempt counter got ahead of the last workspace before an interruption.
            var latest = attempts.Where(a => a.Number <= stage.Attempts).Select(a => a.Number).DefaultIfEmpty(0).Max();
            foreach (var (name, number) in attempts)
            {
                if (number > stage.Attempts || (!stage.Done && number >= latest)
                    || name.Equals(stage.Checkpoint, StringComparison.OrdinalIgnoreCase))
                    retained++;
                else
                    removable.Add(new($"workspaces/{project}/{stage.Id}/{name}", stage.Id, name));
            }
        }
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project + "\n" + string.Join('\n', removable.Select(a => a.Relative)))));
        return new(id, removable, retained);
    }

    internal static void DeleteTree(string root) => AttemptCleanup.DeleteTree(root);

    internal static long EstimateBytes(string root, CancellationToken ct)
    {
        // Get the size from the enumeration itself (no additional stat per file on Windows).
        var entries = new FileSystemEnumerable<long>(root, (ref FileSystemEntry entry) => entry.Length, PlainTree)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
        };
        long bytes = 0;
        foreach (var size in entries)
        {
            ct.ThrowIfCancellationRequested();
            bytes += size;
        }
        return bytes;
    }

    private sealed record Attempt(string Relative, string TaskId, string Name);
    private sealed record Plan(string Id, List<Attempt> Removable, int Retained);
}

internal sealed record CleanupPreview(string PreviewId, int RemovableAttempts, int RetainedAttempts, long EstimatedBytes);
internal sealed record CleanupResult(int DeletedAttempts, int FailedAttempts);
internal sealed class CleanupConflict(string message) : Exception(message);
