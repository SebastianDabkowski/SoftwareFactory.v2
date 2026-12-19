using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SoftwareFactory.Core;

internal sealed partial class WorkspaceCleanup(FactoryStore store, ILogger<WorkspaceCleanup> log)
{
    private static readonly EnumerationOptions PlainEntries = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    private static readonly EnumerationOptions PlainTree = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false, RecurseSubdirectories = true };

    [GeneratedRegex(@"\Aattempt-([0-9]{2,10})-[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptName();

    public CleanupPreview Preview(string project, CancellationToken ct)
    {
        using var projectLock = Acquire(project);
        var plan = BuildPlan(project);
        long bytes = 0;
        foreach (var item in plan.Removable)
        {
            ct.ThrowIfCancellationRequested();
            bytes += EstimateBytes(item.Directory, ct) + new FileInfo(item.Baseline).Length;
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
                _ = FactoryStore.SafePath(store.Root, item.Relative);
                _ = FactoryStore.SafePath(store.Root, item.Relative + ".baseline.json");
                DeleteTree(item.Directory);
                File.Delete(item.Baseline);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                failures++;
                log.LogWarning(ex, "Could not fully remove historical workspace {Workspace}", item.Relative);
            }
        }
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

        var stages = new List<Stage>
        {
            new("business", state.Business.Attempts, state.Business.Status == WorkStatus.Done, null),
            new("deployment", state.Deployment.Attempts, state.Deployment.Status == WorkStatus.Done, state.Deployment.ReworkWorkspace),
            // Planning never restores a workspace. Keep any attempt for a sprint not yet recorded.
            new("sprint-planning", state.Sprints.Select(s => s.Number).DefaultIfEmpty(0).Max(), true, null)
        };
        var retired = state.RetiredTasks.Select(t => t.Task.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        stages.AddRange((state.Plan?.Tasks ?? []).Where(t => !retired.Contains(t.Id)).Select(t =>
            new Stage(FactoryStore.ValidateId(t.Id), t.Attempts, t.Status == WorkStatus.Done, t.ReworkWorkspace)));

        var removable = new List<Attempt>();
        var retained = 0;
        foreach (var group in stages.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            // Skip ambiguous IDs (including collisions with a virtual stage).
            if (group.Count() != 1) continue;
            var stage = group.Single();
            var relative = $"workspaces/{project}/{stage.Id}";
            var taskRoot = FactoryStore.SafePath(store.Root, relative);
            if (!Directory.Exists(taskRoot)) continue;
            var baselines = new DirectoryInfo(taskRoot).EnumerateFiles("*.baseline.json", PlainEntries)
                .Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            var attempts = new List<(DirectoryInfo Directory, int Number)>();
            foreach (var directory in new DirectoryInfo(taskRoot).EnumerateDirectories("attempt-*", PlainEntries).OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                var match = AttemptName().Match(directory.Name);
                if (match.Success && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    && number >= 1 && baselines.Contains(directory.Name + ".baseline.json")) attempts.Add((directory, number));
            }
            if (attempts.Count == 0) continue;
            // Preserve the exact checkpoint and the newest attempt for unfinished work, even if
            // the saved attempt counter got ahead of the last workspace before an interruption.
            var latest = attempts.Where(a => a.Number <= stage.Attempts).Select(a => a.Number).DefaultIfEmpty(0).Max();
            foreach (var (directory, number) in attempts)
            {
                if (number > stage.Attempts || (!stage.Done && number >= latest)
                    || directory.Name.Equals(stage.Checkpoint, StringComparison.OrdinalIgnoreCase))
                    retained++;
                else
                    removable.Add(new($"{relative}/{directory.Name}", directory.FullName, directory.FullName + ".baseline.json"));
            }
        }
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project + "\n" + string.Join('\n', removable.Select(a => a.Relative)))));
        return new(id, removable, retained);
    }

    internal static void DeleteTree(string root)
    {
        if (OperatingSystem.IsWindows())
        {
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
        Directory.Delete(root, recursive: true); // .NET does not recurse through reparse points.
    }

    private static long EstimateBytes(string root, CancellationToken ct)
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

    private sealed record Stage(string Id, int Attempts, bool Done, string? Checkpoint);
    private sealed record Attempt(string Relative, string Directory, string Baseline);
    private sealed record Plan(string Id, List<Attempt> Removable, int Retained);
}

internal sealed record CleanupPreview(string PreviewId, int RemovableAttempts, int RetainedAttempts, long EstimatedBytes);
internal sealed record CleanupResult(int DeletedAttempts, int FailedAttempts);
internal sealed class CleanupConflict(string message) : Exception(message);
