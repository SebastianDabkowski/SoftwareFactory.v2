namespace SoftwareFactory.Core;

public sealed record StageReleaseSnapshot(string Id, string SourcePath, string Fingerprint, string? Version);

/// <summary>Creates a private source snapshot; it does not start or publish an application.</summary>
public static class StageReleaseSnapshots
{
    public static StageReleaseSnapshot Read(FactoryStore store, string project, string id)
    {
        var root = FactoryStore.SafePath(store.ProjectPath(project), ".factory/stage-releases/" + FactoryStore.ValidateId(id));
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FactoryStore.SafePath(root, "release.json")));
        var metadata = document.RootElement;
        if (metadata.GetProperty("id").GetString() != id || metadata.GetProperty("name").GetString() != project)
            throw new InvalidDataException("Stage release identity mismatch.");
        var fingerprint = metadata.GetProperty("fingerprint").GetString() ?? throw new InvalidDataException("Missing release fingerprint.");
        var version = metadata.GetProperty("version").GetString();
        return new(id, FactoryStore.SafePath(root, "source"), fingerprint, version);
    }

    public static LocalDeployment ReadPlan(FactoryStore store, string project, string id)
    {
        Read(store, project, id); // Validate release identity before using its saved plan.
        var root = FactoryStore.SafePath(store.ProjectPath(project), ".factory/stage-releases/" + FactoryStore.ValidateId(id));
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FactoryStore.SafePath(root, "release.json")));
        if (!document.RootElement.TryGetProperty("deployment", out var deployment))
            throw new InvalidDataException("Stage release has no saved deployment plan.");
        return DeploymentValidator.StagePlan(Json.Parse<LocalDeployment>(deployment.GetRawText()));
    }

    // Caller holds the project lifecycle lock while reading the accepted sources.
    public static StageReleaseSnapshot Create(FactoryStore store, ProjectState state)
    {
        if (state.Status != ProjectStatus.Completed || state.Deployment.Status != WorkStatus.Done || state.Deployment.Plan is null
            || state.Plan is null || state.Plan.Tasks.Any(task => task.Status != WorkStatus.Done)
            || state.Bugs.Any(bug => bug.Status != BugStatus.Resolved))
            throw new InvalidOperationException("Stage snapshot requires a completed, accepted project without open work.");
        DeploymentValidator.Validate(state.Deployment.Plan);
        var source = store.ProjectPath(state.Name);
        var fingerprint = SprintReports.SourceFingerprint(source);
        if (fingerprint.Length == 0 || state.ApplicationVersion.Fingerprint != fingerprint)
            throw new InvalidOperationException("Accepted source fingerprint is missing or changed; verify the project before creating a stage snapshot.");
        var id = Guid.NewGuid().ToString("N");
        var container = FactoryStore.SafePath(source, ".factory/stage-releases/" + id);
        var snapshot = FactoryStore.SafePath(container, "source");
        Directory.CreateDirectory(snapshot);
        try
        {
            CopySource(source, snapshot);
            if (SprintReports.SourceFingerprint(source) != fingerprint)
                throw new IOException("Accepted sources changed while the stage snapshot was being copied.");
            FactoryStore.AtomicWrite(FactoryStore.SafePath(container, "release.json"), Json.Serialize(new
            {
                Id = id, state.Name, Fingerprint = fingerprint, state.ApplicationVersion.Version,
                CreatedAt = DateTimeOffset.UtcNow, Deployment = state.Deployment.Plan
            }));
            return new(id, snapshot, fingerprint, state.ApplicationVersion.Version);
        }
        catch
        {
            if (Directory.Exists(container)) Directory.Delete(container, recursive: true);
            throw;
        }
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
