using System.IO.Compression;
using System.Security.Cryptography;
using SoftwareFactory.Core;

internal static class ProjectCodeArchive
{
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".secrets", ".npmrc", ".envrc", ".ssh", "id_rsa", "id_ed25519"
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".db-shm", ".db-wal", ".sqlite", ".sqlite3", ".sqlite-shm", ".sqlite-wal",
        ".sqlite3-shm", ".sqlite3-wal", ".key", ".pem", ".pfx", ".p12"
    };

    public static async Task<FileStream> CreateAsync(string projectRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var integration = FactoryStore.SafePath(projectRoot, ".factory/integration.json");
        RequireStableSources(integration);
        var snapshot = WorkspaceManager.Hashes(projectRoot).Where(file => Include(file.Key)).ToArray();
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
            var current = WorkspaceManager.Hashes(projectRoot);
            if (current.Keys.Count(Include) != snapshot.Length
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
        if (relative.Split('/').Any(ExcludedNames.Contains)) return false;
        var name = Path.GetFileName(relative);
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
