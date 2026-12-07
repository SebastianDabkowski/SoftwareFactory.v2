namespace SoftwareFactory.Core;

public sealed record StageRuntimeState(string Project, ApplicationRuntime Runtime, List<LocalService> Services);

/// <summary>Separate stage snapshot; the stage supervisor must hold LockStageRuntime when writing.</summary>
public sealed class StageRuntimeStateStore(FactoryStore store)
{
    private string PathFor(string project) => FactoryStore.SafePath(store.ProjectPath(project), ".factory/stage-runtime.json");

    public StageRuntimeState? Read(string project)
    {
        _ = store.Load(project); // Do not create or accept a runtime for a non-existent project.
        var path = PathFor(project);
        if (!File.Exists(path)) return null;
        var state = Json.Parse<StageRuntimeState>(File.ReadAllText(path));
        Validate(project, state);
        return state;
    }

    public void Save(string project, StageRuntimeState state)
    {
        _ = store.Load(project);
        Validate(project, state);
        FactoryStore.AtomicWrite(PathFor(project), Json.Serialize(state));
    }

    private static void Validate(string project, StageRuntimeState state)
    {
        if (state.Project != project || state.Runtime is null || state.Services is null || state.Services.Count > 5)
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
