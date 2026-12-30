namespace SoftwareFactory.Core;

/// <summary>Recognizes an application that explicitly supports a configurable Vite base path.</summary>
public static class FrontendMount
{
    internal const int PublicBuildTimeoutSeconds = 120;

    internal static string? PublicBuildDirectory(FactoryStore store, string project)
    {
        var root = store.ProjectPath(project);
        var path = FactoryStore.SafePath(root, ".factory/public-vite-build.json");
        if (!File.Exists(path)) return null;
        var directory = Json.Parse<string>(File.ReadAllText(path));
        _ = FactoryStore.SafePath(root, directory);
        return directory;
    }

    public static bool SupportsBasePath(string root, IReadOnlyList<LocalService> services)
    {
        foreach (var service in services.Where(IsFrontend))
        {
            var directory = FactoryStore.SafePath(root, service.Command.WorkingDirectory);
            foreach (var name in new[] { "vite.config.ts", "vite.config.js", "vite.config.mjs", "vite.config.mts" })
            {
                var file = FactoryStore.SafePath(directory, name);
                if (!File.Exists(file) || new FileInfo(file).Length > 1024 * 1024) continue;
                var content = File.ReadAllText(file);
                if (content.Contains("VITE_BASE_PATH", StringComparison.Ordinal) || content.Contains("CRM_BASE_PATH", StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }
    public static bool IsFrontend(LocalService service) => service.Name.Equals("frontend", StringComparison.OrdinalIgnoreCase)
        || service.Name.Equals("web", StringComparison.OrdinalIgnoreCase) || service.Name.Equals("ui", StringComparison.OrdinalIgnoreCase)
        || service.Name.Equals("stage-frontend", StringComparison.OrdinalIgnoreCase);
    public static string PathFor(string project, string environment) => environment == "production"
        ? $"/app/{FactoryStore.ValidateId(project)}/" : $"/app/{FactoryStore.ValidateId(project)}/{environment}/";
    public static string HealthUrl(LocalService service, string? prefix) => prefix is not null && IsFrontend(service)
        ? new Uri(DeploymentValidator.HealthUri(service.HealthUrl), prefix).ToString() : service.HealthUrl;

    internal static string? ProxyHealthUrl(LocalService service, string? prefix)
    {
        if (service.ProxyHealthUrl is not { } address || prefix is null || !IsFrontend(service)) return service.ProxyHealthUrl;
        var uri = DeploymentValidator.HealthUri(address);
        return uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) ? address
            : new UriBuilder(uri) { Path = prefix + uri.AbsolutePath.TrimStart('/') }.Uri.ToString();
    }

    internal static Dictionary<string, string> BaseEnvironment(string? prefix) => prefix is null ? [] : new()
    {
        ["VITE_BASE_PATH"] = prefix,
        ["CRM_BASE_PATH"] = prefix
    };

    internal static Dictionary<string, string> StageEnvironment(LocalService service, List<LocalService> services, string? prefix)
    {
        if (!IsFrontend(service) || prefix is null) return [];
        var environment = BaseEnvironment(prefix);
        environment["PORT"] = DeploymentValidator.HealthUri(service.HealthUrl).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var backend = services.FirstOrDefault(candidate => candidate.Name.Equals("backend", StringComparison.OrdinalIgnoreCase)
            || candidate.Name.Equals("api", StringComparison.OrdinalIgnoreCase)
            || candidate.Name.Equals("stage-backend", StringComparison.OrdinalIgnoreCase));
        if (backend is not null)
        {
            var origin = DeploymentValidator.HealthUri(backend.HealthUrl).GetLeftPart(UriPartial.Authority);
            foreach (var key in new[] { "CRM_API_PROXY_TARGET", "VITE_API_PROXY_TARGET", "API_PROXY_TARGET", "CRM_DEV_API_ORIGIN" })
                environment[key] = origin;
        }
        return environment;
    }
}
