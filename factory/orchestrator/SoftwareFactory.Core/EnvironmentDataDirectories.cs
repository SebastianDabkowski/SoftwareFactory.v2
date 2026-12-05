namespace SoftwareFactory.Core;

public enum FactoryEnvironment { Dev, Stage }

/// <summary>Separate file-backed application data while retaining the existing dev data path.</summary>
public static class EnvironmentDataDirectories
{
    public static string GetOrCreate(FactoryStore store, string project, FactoryEnvironment environment)
    {
        var relative = environment switch
        {
            FactoryEnvironment.Dev => ".factory/data",
            FactoryEnvironment.Stage => ".factory/stage-data",
            _ => throw new ArgumentOutOfRangeException(nameof(environment))
        };
        return Directory.CreateDirectory(FactoryStore.SafePath(store.ProjectPath(project), relative)).FullName;
    }
}
