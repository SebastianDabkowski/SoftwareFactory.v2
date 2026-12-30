namespace SoftwareFactory.Core;

public enum FactoryEnvironment { Dev, Stage, Production }

public static class ReleaseEnvironment
{
    public static string Key(this FactoryEnvironment environment) => environment switch
    {
        FactoryEnvironment.Stage => "stage",
        FactoryEnvironment.Production => "production",
        _ => throw new ArgumentOutOfRangeException(nameof(environment), "Releases are served on Stage or Prod.")
    };
}

/// <summary>Separate file-backed application data while retaining the existing dev data path.</summary>
public static class EnvironmentDataDirectories
{
    public static string GetOrCreate(FactoryStore store, string project, FactoryEnvironment environment)
    {
        var relative = environment switch
        {
            FactoryEnvironment.Dev => ".factory/data",
            FactoryEnvironment.Stage => ".factory/stage-data",
            FactoryEnvironment.Production => ".factory/production-data",
            _ => throw new ArgumentOutOfRangeException(nameof(environment))
        };
        return Directory.CreateDirectory(FactoryStore.SafePath(store.ProjectPath(project), relative)).FullName;
    }
}
