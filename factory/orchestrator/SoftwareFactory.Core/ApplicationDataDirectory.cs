namespace SoftwareFactory.Core;

internal sealed class ApplicationDataDirectory : IDisposable
{
    public const string EnvironmentKey = "FACTORY_DATA_DIR";
    public string Path { get; } = Directory.CreateTempSubdirectory("sf-app-data-").FullName;

    public static string ForRuntime(FactoryStore store, string project) =>
        Directory.CreateDirectory(FactoryStore.SafePath(store.ProjectPath(project), ".factory/data")).FullName;

    public static IReadOnlyDictionary<string, string> ForProbe(string path, DockerPostgresLease? postgres)
    {
        var environment = postgres is null ? new Dictionary<string, string>() : new Dictionary<string, string>(postgres.Environment);
        environment[EnvironmentKey] = path;
        return environment;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
