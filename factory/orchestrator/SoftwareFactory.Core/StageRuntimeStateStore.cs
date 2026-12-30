namespace SoftwareFactory.Core;

public sealed record StageRuntimeState(string Project, ApplicationRuntime Runtime, List<LocalService> Services);

/// <summary>Only the supervisor holding the target's lifetime lease writes this file.</summary>
public sealed class StageRuntimeStateStore(FactoryStore store, FactoryEnvironment environment = FactoryEnvironment.Stage)
{
    private string PathFor(string project)
    {
        if (!File.Exists(store.StatePath(project))) throw new FileNotFoundException("Project state not found.");
        return FactoryStore.SafePath(store.ProjectPath(project), $".factory/{environment.Key()}-runtime.json");
    }

    public StageRuntimeState? Read(string project)
    {
        var path = PathFor(project);
        if (!File.Exists(path)) return null;
        var state = Json.Parse<StageRuntimeState>(File.ReadAllText(path));
        Validate(project, state);
        return state;
    }

    public void Save(string project, StageRuntimeState state)
    {
        Validate(project, state);
        FactoryStore.AtomicWrite(PathFor(project), Json.Serialize(state));
    }

    private static void Validate(string project, StageRuntimeState state)
    {
        if (state.Project != project || state.Runtime is null || state.Services is null || state.Services.Count > 5
            || state.Runtime.ReleaseId is { } id && !Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException("Invalid stage runtime state.");
        foreach (var service in state.Services)
        {
            FactoryStore.ValidateId(service.Name);
            _ = DeploymentValidator.HealthUri(service.HealthUrl);
        }
        if (state.Runtime.Urls is null || state.Runtime.Urls.Any(url => !state.Services.Any(service => service.HealthUrl == url)))
            throw new InvalidDataException("Stage runtime URLs must refer to its declared services.");
    }
}
