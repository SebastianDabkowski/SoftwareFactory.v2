using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public sealed record StageAdminCredentials(string Login, string Password)
{
    // The stored login is a stable base name. Only format it at the runtime and panel boundaries.
    public StageAdminCredentials ForBootstrap(LocalProbeBootstrap bootstrap) =>
        this with { Login = bootstrap.TestIdentifier(Login) };

    internal void ApplyToService(LocalDeployment plan, LocalService service, IDictionary<string, string?> environment,
        string dataDirectory, string? publicBasePath = null)
    {
        if (plan.ProbeBootstrap is not { } bootstrap) return;
        var target = plan.Services.FirstOrDefault(s => s.Name.Equals("backend", StringComparison.OrdinalIgnoreCase)
            || s.Name.Equals("api", StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            // A single server can host both the UI and API. Avoid guessing among multiple workers.
            var candidates = plan.Services.Count == 1 ? plan.Services : plan.Services.Where(s => !FrontendMount.IsFrontend(s)).ToList();
            if (candidates.Count != 1)
                throw new InvalidDataException("A bootstrap account requires a single server or a service named backend or api.");
            target = candidates[0];
        }
        if (!ReferenceEquals(service, target))
        {
            // The child process may otherwise inherit these keys from the supervisor's environment.
            environment.Remove(bootstrap.LoginEnvironment);
            environment.Remove(bootstrap.PasswordEnvironment);
            return;
        }
        environment[bootstrap.LoginEnvironment] = ForBootstrap(bootstrap).Login;
        environment[bootstrap.PasswordEnvironment] = Password;
        if (bootstrap.DataDirectoryEnvironment is { } dataName) environment[dataName] = dataDirectory;
        ApplyCrmPathBase(bootstrap, environment, publicBasePath);
    }

    internal static void ApplyCrmPathBase(LocalProbeBootstrap bootstrap, IDictionary<string, string?> environment, string? publicBasePath)
    {
        // The proxy can strip the mount before forwarding. CRM still needs the browser-facing
        // path to scope its session and CSRF cookies separately for every project and environment.
        if (bootstrap is { LoginEnvironment: "CRM__BootstrapEmail", PasswordEnvironment: "CRM__BootstrapPassword" }
            && publicBasePath?.Split('/') is ["", "app", { Length: > 0 }, "dev" or "stage", ""] or ["", "app", { Length: > 0 }, ""])
            environment["CRM_PATH_BASE"] = publicBasePath.TrimEnd('/');
    }
}

/// <summary>Private bootstrap credentials scoped to a project's persistent environment.</summary>
public sealed class StageAdminCredentialStore(FactoryStore store, FactoryEnvironment environment = FactoryEnvironment.Stage)
{
    private readonly byte[] Entropy = Encoding.UTF8.GetBytes(environment == FactoryEnvironment.Stage
        ? "SoftwareFactory.StageAdmin.v1" : "SoftwareFactory.ProductionAdmin.v1");
    private string Login => $"factory-{environment.Key()}-admin";
    private string PathFor(string project) => FactoryStore.SafePath(store.ProjectPath(project), $".factory/{environment.Key()}-admin.credentials");

    public StageAdminCredentials? Read(string project)
    {
        var path = PathFor(project);
        if (!File.Exists(path)) return null;
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new UnauthorizedAccessException("Stage administrator credentials must be private to the factory user.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length is 0 or > 4096) throw new InvalidDataException("Invalid stage credentials file.");
        var clear = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) : bytes;
        try
        {
            var value = Json.Parse<StageAdminCredentials>(Encoding.UTF8.GetString(clear));
            if (value.Login != Login || value.Password is not { Length: 52 } || !value.Password.StartsWith("Aa1!", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid stage credentials file.");
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    // Called under a runtime lease. Never silently replace existing credentials.
    public StageAdminCredentials GetOrCreate(string project)
    {
        if (Read(project) is { } existing) return existing;
        var value = new StageAdminCredentials(Login, "Aa1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        var clear = Encoding.UTF8.GetBytes(Json.Serialize(value));
        try
        {
            var bytes = OperatingSystem.IsWindows() ? ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser) : clear;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new FileStream(PathFor(project), options);
            file.Write(bytes); file.Flush(flushToDisk: true);
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
