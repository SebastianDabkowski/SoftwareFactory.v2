using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.AspNetCore.RateLimiting;
using SoftwareFactory.Core;

internal static class ProjectCodeArchive
{
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".secrets", ".npmrc", ".envrc", ".ssh", ".aws", ".azure", ".netrc", ".git-credentials",
        ".git", ".factory", ".pi", ".auth", ".playwright", ".vite", ".cache", ".vs", "__pycache__", ".venv",
        "id_rsa", "id_ed25519", "id_dsa", "id_ecdsa", "secrets.json", "credentials.json", "storageState.json",
        "auth-state.json", "appsettings.Local.json", "appsettings.Secrets.json"
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".db-shm", ".db-wal", ".sqlite", ".sqlite3", ".sqlite-shm", ".sqlite-wal",
        ".sqlite3-shm", ".sqlite3-wal", ".db-journal", ".sqlite-journal", ".sqlite3-journal", ".log",
        ".key", ".pem", ".pfx", ".p12", ".jks", ".keystore", ".kdbx", ".ppk"
    };

    private const string Policy = "project-code-download";

    public static void ConfigureLimits(RateLimiterOptions options) =>
        options.AddConcurrencyLimiter(Policy, limits => { limits.PermitLimit = 2; limits.QueueLimit = 0; });

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/projects/{name}/source.zip", DownloadAsync).RequireRateLimiting(Policy);

    private static async Task<IResult> DownloadAsync(string name, HttpContext context, FactoryStore store, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        try { FactoryStore.ValidateId(name.Any(char.IsControl) ? "" : name); }
        catch (ArgumentException) { return Results.Problem(statusCode: 400, title: "Nieprawidłowy identyfikator projektu."); }
        try
        {
            var root = FactoryStore.SafePath(store.Root, $"projects/{name}");
            if (!File.Exists(FactoryStore.SafePath(root, ".factory/state.json")))
                return Results.Problem(statusCode: 404, title: "Nie znaleziono projektu.");
            var archive = await CreateAsync(root, ct);
            return archive == null
                ? Results.Problem(statusCode: 409, title: "Projekt nie zawiera jeszcze plików do pobrania.")
                : Results.File(archive, "application/zip", $"{name}-main.zip");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Results.Problem(statusCode: 409, title: "Nie można teraz przygotować ZIP-a z zaakceptowanego kodu. Spróbuj ponownie.");
        }
    }

    private static async Task<FileStream?> CreateAsync(string projectRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var integration = FactoryStore.SafePath(projectRoot, ".factory/integration.json");
        RequireStableSources(integration);
        var snapshot = WorkspaceManager.Hashes(projectRoot, Include, ct);
        if (snapshot.Count == 0) return null;
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var archive = new FileStream(Path.Combine(Path.GetTempPath(), $"factory-source-{Guid.NewGuid():N}.zip"), options);
        try
        {
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            {
                var buffer = new byte[64 * 1024];
                foreach (var (relative, expectedHash) in snapshot)
                {
                    ct.ThrowIfCancellationRequested();
                    var sourcePath = FactoryStore.SafePath(projectRoot, relative);
                    await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                        buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using var entry = zip.CreateEntry(relative, CompressionLevel.Fastest).Open();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int count;
                    while ((count = await input.ReadAsync(buffer, ct)) != 0)
                    {
                        hash.AppendData(buffer, 0, count);
                        await entry.WriteAsync(buffer.AsMemory(0, count), ct);
                    }
                    if (Convert.ToHexString(hash.GetHashAndReset()) != expectedHash)
                        throw new IOException("Accepted project sources changed during archive creation.");
                }
            }
            ct.ThrowIfCancellationRequested();
            RequireStableSources(integration);
            var current = WorkspaceManager.Hashes(projectRoot, Include, ct);
            if (current.Count != snapshot.Count
                || snapshot.Any(file => current.GetValueOrDefault(file.Key) != file.Value))
                throw new IOException("Accepted project sources changed during archive creation.");
            archive.Position = 0;
            return archive;
        }
        catch
        {
            await archive.DisposeAsync();
            throw;
        }
    }

    private static bool Include(string relative)
    {
        var name = Path.GetFileName(relative);
        if (ExcludedNames.Contains(name)) return false;
        var extension = Path.GetExtension(name);
        if (ExcludedExtensions.Contains(extension)) return false;
        return !(name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
            || extension.Equals(".example", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sample", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".template", StringComparison.OrdinalIgnoreCase);
    }

    private static void RequireStableSources(string integration)
    {
        if (File.Exists(integration)) throw new IOException("Project source integration is in progress.");
    }
}
