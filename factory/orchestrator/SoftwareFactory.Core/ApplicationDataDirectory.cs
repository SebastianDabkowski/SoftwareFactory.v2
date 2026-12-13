namespace SoftwareFactory.Core;

internal sealed class ApplicationDataDirectory : IDisposable
{
    public const string EnvironmentKey = "FACTORY_DATA_DIR";
    public string Path { get; } = Directory.CreateTempSubdirectory("sf-app-data-").FullName;

    public static string ForRuntime(FactoryStore store, string project) =>
        EnvironmentDataDirectories.GetOrCreate(store, project, FactoryEnvironment.Dev);

    public static IReadOnlyDictionary<string, string> ForProbe(string path, DockerPostgresLease? postgres)
    {
        var environment = postgres is null ? new Dictionary<string, string>() : new Dictionary<string, string>(postgres.Environment);
        environment[EnvironmentKey] = path;
        return environment;
    }

    public static IReadOnlyDictionary<string, string> ForProbe(string path, DockerPostgresLease? postgres, LocalProbeBootstrap? bootstrap, out string? password)
    {
        var environment = new Dictionary<string, string>(ForProbe(path, postgres));
        password = null;
        if (bootstrap is null) return environment;
        password = "Aa1!" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        environment[bootstrap.LoginEnvironment] = bootstrap.TestIdentifier("factory-probe-admin");
        environment[bootstrap.PasswordEnvironment] = password;
        if (bootstrap.DataDirectoryEnvironment is { } dataName) environment[dataName] = path;
        return environment;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
