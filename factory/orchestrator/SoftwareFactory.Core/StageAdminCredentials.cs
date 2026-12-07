using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public sealed record StageAdminCredentials(string Login, string Password);

/// <summary>Private bootstrap credentials for one project's persistent staging data.</summary>
public sealed class StageAdminCredentialStore(FactoryStore store)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SoftwareFactory.StageAdmin.v1");
    private static string PathFor(FactoryStore store, string project) => FactoryStore.SafePath(store.ProjectPath(project), ".factory/stage-admin.credentials");

    public StageAdminCredentials? Read(string project)
    {
        var path = PathFor(store, project);
        if (!File.Exists(path)) return null;
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new UnauthorizedAccessException("Stage administrator credentials must be private to the factory user.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length is 0 or > 4096) throw new InvalidDataException("Invalid stage credentials file.");
        var clear = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) : bytes;
        try
        {
            var value = Json.Parse<StageAdminCredentials>(Encoding.UTF8.GetString(clear));
            if (value.Login != "factory-stage-admin" || value.Password is not { Length: 52 } || !value.Password.StartsWith("Aa1!", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid stage credentials file.");
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    // Called while the project lock is held. Never silently replace existing credentials.
    public StageAdminCredentials GetOrCreate(string project)
    {
        if (Read(project) is { } existing) return existing;
        var value = new StageAdminCredentials("factory-stage-admin", "Aa1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        var clear = Encoding.UTF8.GetBytes(Json.Serialize(value));
        try
        {
            var bytes = OperatingSystem.IsWindows() ? ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser) : clear;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new FileStream(PathFor(store, project), options);
            file.Write(bytes); file.Flush(flushToDisk: true);
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
