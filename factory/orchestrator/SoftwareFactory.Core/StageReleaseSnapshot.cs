namespace SoftwareFactory.Core;

public sealed record StageReleaseSnapshot(string Id, string SourcePath, string Fingerprint, string? Version)
{
    internal bool Imported { get; init; }
    internal string? Manifest { get; init; }
    internal bool BuildFrontend { get; init; }
}

/// <summary>Creates a private source snapshot; it does not start or publish an application.</summary>
public static class StageReleaseSnapshots
{
    private sealed record Metadata(string Id, string Name, string Fingerprint, string? Version,
        DateTimeOffset CreatedAt, LocalDeployment Deployment, ApplicationRelease? Summary = null, bool Imported = false,
        string? Manifest = null, bool BuildFrontend = false, bool Increment = false);

    private static string DirectoryFor(FactoryStore store, string project, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid release identifier.");
        return FactoryStore.SafePath(store.ProjectPath(project), ".factory/stage-releases/" + id);
    }

    private static Metadata Load(FactoryStore store, string project, string id)
    {
        var root = DirectoryFor(store, project, id);
        var metadata = Json.Parse<Metadata>(File.ReadAllText(FactoryStore.SafePath(root, "release.json")));
        if (metadata.Id != id || metadata.Name != project || string.IsNullOrEmpty(metadata.Fingerprint)
            || metadata.Deployment is null || metadata.Summary is { } summary && (summary.Id != id || summary.Version != metadata.Version))
            throw new InvalidDataException("Stage release identity mismatch.");
        return metadata;
    }

    public static StageReleaseSnapshot Read(FactoryStore store, string project, string id)
    {
        var metadata = Load(store, project, id);
        return new(id, FactoryStore.SafePath(DirectoryFor(store, project, id), "source"), metadata.Fingerprint, metadata.Version)
        {
            Imported = metadata.Imported, Manifest = metadata.Manifest,
            BuildFrontend = metadata.BuildFrontend || metadata.Manifest is null && FrontendMount.PublicBuildDirectory(store, project) is not null
        };
    }

    public static LocalDeployment ReadPlan(FactoryStore store, string project, string id)
    {
        var metadata = Load(store, project, id);
        return DeploymentValidator.StagePlan(metadata.Deployment, metadata.Increment);
    }

    internal static LocalDeployment ReadDeployment(FactoryStore store, string project, string id) =>
        Load(store, project, id).Deployment;

    public static IReadOnlyList<ApplicationRelease> List(FactoryStore store, ProjectState state)
    {
        var root = FactoryStore.SafePath(store.ProjectPath(state.Name), ".factory/stage-releases");
        if (!Directory.Exists(root)) return [];
        var result = new List<ApplicationRelease>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                var metadata = Load(store, state.Name, id);
                if (!Directory.Exists(FactoryStore.SafePath(directory, "source"))) continue;
                _ = DeploymentValidator.StagePlan(metadata.Deployment, metadata.Increment);
                // Older snapshots can only inherit a report for the exact accepted revision, never a later run.
                result.Add(metadata.Summary ?? ApplicationRelease.Describe(id, metadata.Version, metadata.CreatedAt,
                    state.Sprints.LastOrDefault(s => s.Status == SprintStatus.Completed && s.FinishedAt <= metadata.CreatedAt
                        && s.Report?.Version.Fingerprint == metadata.Fingerprint && s.Report.Version.Version == metadata.Version)));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Text.Json.JsonException or ArgumentException)
            { /* Unpublished or damaged archives cannot hide other versions or break the project view. */ }
        }
        return result.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
    }

    // Caller holds the project lifecycle lock while reading the accepted sources.
    public static StageReleaseSnapshot Create(FactoryStore store, ProjectState state)
    {
        if (state.Status != ProjectStatus.Completed || state.Deployment.Status != WorkStatus.Done || state.Deployment.Plan is null
            || state.Plan is null || state.Plan.Tasks.Any(task => task.Status != WorkStatus.Done)
            || state.Bugs.Any(bug => bug.Status != BugStatus.Resolved))
            throw new InvalidOperationException("Stage snapshot requires a completed, accepted project without open work.");
        return Save(store, state, state.Sprints.LastOrDefault(s => s.Status == SprintStatus.Completed
            && s.Report?.Version.Fingerprint == state.ApplicationVersion.Fingerprint), state.Deployment.Plan);
    }

    // Called only after probing a clean copy of this exact increment, under the sprint lock.
    internal static StageReleaseSnapshot CreateIncrement(FactoryStore store, ProjectState state, SprintRecord sprint, LocalDeployment plan)
    {
        if (state.Status != ProjectStatus.Planned || sprint.Status != SprintStatus.Completed || sprint.FinishedAt is null
            || sprint.Report?.Version.Fingerprint != state.ApplicationVersion.Fingerprint || sprint.Report?.Tasks.Count is not > 0
            || sprint.Report.Tasks.Any(t => t.Status != WorkStatus.Done) || sprint.RemainingBugIds.Count > 0)
            throw new InvalidOperationException("The selected increment is not accepted.");
        return Save(store, state, sprint, plan, increment: true);
    }

    private static StageReleaseSnapshot Save(FactoryStore store, ProjectState state, SprintRecord? sprint, LocalDeployment plan,
        bool increment = false)
    {
        if (!increment) DeploymentValidator.Validate(plan);
        var source = store.ProjectPath(state.Name);
        var fingerprint = SprintReports.SourceFingerprint(source);
        if (fingerprint.Length == 0 || state.ApplicationVersion.Fingerprint != fingerprint)
            throw new InvalidOperationException("Accepted source fingerprint is missing or changed; verify the project before creating a stage snapshot.");
        var stage = DeploymentValidator.StagePlan(plan, increment);
        DeploymentValidator.ValidateStageCommands(stage, source);
        var previous = List(store, state).FirstOrDefault(r => r.SprintId == sprint?.Id && r.Version == state.ApplicationVersion.Version);
        if (previous is not null)
        {
            var prior = Read(store, state.Name, previous.Id);
            if (prior.Fingerprint == fingerprint && Json.Serialize(ReadPlan(store, state.Name, prior.Id)) == Json.Serialize(stage)
                && IsIntact(prior)) return prior;
        }
        var id = Guid.NewGuid().ToString("N");
        var container = FactoryStore.SafePath(source, ".factory/stage-releases/" + id);
        var snapshot = FactoryStore.SafePath(container, "source");
        Directory.CreateDirectory(snapshot);
        try
        {
            var files = CopySource(source, snapshot);
            if (SprintReports.SourceFingerprint(source) != fingerprint)
                throw new IOException("Accepted sources changed while the stage snapshot was being copied.");
            var now = DateTimeOffset.UtcNow;
            var summary = ApplicationRelease.Describe(id, state.ApplicationVersion.Version, now, sprint);
            var metadata = new Metadata(id, state.Name, fingerprint, summary.Version, now, plan, summary,
                File.Exists(FactoryStore.SafePath(source, ".factory/import.json")), Digest(files),
                FrontendMount.PublicBuildDirectory(store, state.Name) is not null, increment);
            FactoryStore.AtomicWrite(FactoryStore.SafePath(container, "release.json"), Json.Serialize(metadata));
            return Read(store, state.Name, id);
        }
        catch
        {
            if (Directory.Exists(container)) Directory.Delete(container, recursive: true);
            throw;
        }
    }

    private static string Digest(Dictionary<string, string> hashes) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            Json.Serialize(hashes.OrderBy(p => p.Key, StringComparer.Ordinal)))));

    internal static bool IsIntact(StageReleaseSnapshot release) =>
        Directory.Exists(release.SourcePath) && SprintReports.SourceFingerprint(release.SourcePath, release.Imported) == release.Fingerprint
        && (release.Manifest is null || Digest(WorkspaceManager.Hashes(release.SourcePath)) == release.Manifest);

    internal static StageReleaseSnapshot VerifySource(StageReleaseSnapshot release)
    {
        if (IsIntact(release)) return release;
        // Verify the exact historical set first, then pin the subset we actually copy.
        // Never run or transfer a browser test database, including WAL/SHM sidecars.
        if (release.Manifest is null && Directory.Exists(FactoryStore.SafePath(release.SourcePath, WorkspaceManager.BrowserDataDirectory)))
        {
            var clean = SprintReports.SourceFingerprint(release.SourcePath, release.Imported);
            if (clean.Length > 0 && SprintReports.SourceFingerprint(release.SourcePath, release.Imported, legacyBrowserData: true) == release.Fingerprint
                && SprintReports.SourceFingerprint(release.SourcePath, release.Imported) == clean)
                return release with { Fingerprint = clean };
        }
        throw new InvalidDataException("Release sources are missing or changed.");
    }

    internal static Dictionary<string, string> CopySource(string source, string snapshot)
    {
        var hashes = WorkspaceManager.Hashes(source);
        foreach (var relative in hashes.Keys)
        {
            var target = FactoryStore.SafePath(snapshot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(FactoryStore.SafePath(source, relative), target);
        }
        if (!MatchesSource(snapshot, hashes))
            throw new IOException("Stage sources changed while the snapshot was being copied.");
        return hashes;
    }

    internal static bool MatchesSource(string root, Dictionary<string, string> expected)
    {
        var current = WorkspaceManager.Hashes(root);
        return current.Count == expected.Count && expected.All(pair => current.GetValueOrDefault(pair.Key) == pair.Value);
    }
}
