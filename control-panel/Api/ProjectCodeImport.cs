using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

internal sealed record ImportSummary(int FileCount, int SkippedCount, long ExpandedBytes, string? Wrapper);

/// <summary>Extract only ordinary project files. Never trust paths, permissions or ownership in the archive.</summary>
internal static class ProjectCodeImport
{
    public const long MaxArchiveBytes = 50L * 1024 * 1024;
    private const long MaxExpandedBytes = 200L * 1024 * 1024;
    private const int MaxEntries = 10_000;
    private const int MaxFileBytes = 32 * 1024 * 1024;
    private const string ErrorPrefix = "Import ZIP: ";
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        ".factory", ".pi", ".codex", ".agents", ".claude", ".cursor", ".mcp.json", "AGENTS.md", "CLAUDE.md",
        ".git", ".svn", ".hg", ".vs", ".idea", ".vscode", "__MACOSX", ".DS_Store", "Thumbs.db",
        ".secrets", ".npmrc", ".envrc", ".ssh", ".aws", ".azure", ".netrc", ".git-credentials",
        ".auth", ".playwright", ".vite", ".cache", "__pycache__", ".venv", "id_rsa", "id_ed25519",
        "id_dsa", "id_ecdsa", "secrets.json", "credentials.json", "storageState.json", "auth-state.json",
        "appsettings.Local.json", "appsettings.Secrets.json"
    };
    private static readonly HashSet<string> BuildDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", "build", "coverage", ".next", "App_Data", ".artifacts",
        "test-results", "playwright-report"
    };
    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".db-shm", ".db-wal", ".sqlite", ".sqlite3", ".sqlite-shm", ".sqlite-wal",
        ".sqlite3-shm", ".sqlite3-wal", ".db-journal", ".sqlite-journal", ".sqlite3-journal", ".log",
        ".key", ".pem", ".pfx", ".p12", ".jks", ".keystore", ".kdbx", ".ppk"
    };
    private static readonly HashSet<string> FactoryDocs = new(StringComparer.OrdinalIgnoreCase)
    {
        "goal.md", "architecture.md", "domain-glossary.md", "feedback", "feedback.md", "feedback-images", "tasks", "sprints",
        "business", "quality", "application-version.json", "raport-koncowy.html"
    };
    private static readonly HashSet<string> ProjectRoots = new(StringComparer.OrdinalIgnoreCase)
        { "src", "tests", "docs" };
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };

    // The parent directory is a trusted staging location, never the active project.
    // Publish only after every entry has passed validation and extraction.
    public static async Task<ImportSummary> ExtractAsync(Stream input, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        destination = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destination);
        if (parent == null || !Directory.Exists(parent) || Path.Exists(destination))
            throw new IOException("Katalog docelowy importu jest niedostępny.");
        var staging = Path.Combine(parent, ".extract-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
        else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var result = await ExtractToStagingAsync(input, staging, ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            return result;
        }
        catch (Exception ex) when (ex is InvalidDataException && !ex.Message.StartsWith(ErrorPrefix, StringComparison.Ordinal)
            || ex is NotSupportedException or ArgumentException or EndOfStreamException)
        {
            throw Invalid("nieprawidłowe, uszkodzone lub nieobsługiwane archiwum.");
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task<ImportSummary> ExtractToStagingAsync(Stream input, string staging, CancellationToken ct)
    {
        // ZipArchive buffers non-seekable streams in memory. Spool with a hard limit instead.
        using var file = new FileStream(staging + ".zip", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (file.Position + read > MaxArchiveBytes) throw Invalid("plik przekracza 50 MiB.");
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        LimitCentralDirectory(file);
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxEntries) throw Invalid("maksymalna liczba wpisów to 10 000.");
        var files = new List<(ZipArchiveEntry Entry, string[] Parts)>();
        long expanded = 0;
        var skipped = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var directory = entry.FullName.EndsWith('/');
            var type = (entry.ExternalAttributes >> 16) & 0xF000;
            if (entry.IsEncrypted || (entry.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                || type != 0 && type != (directory ? 0x4000 : 0x8000) || directory && entry.Length != 0)
                throw Invalid("archiwum zawiera dowiązanie, plik specjalny lub zaszyfrowany.");
            var parts = ParsePath(directory ? entry.FullName[..^1] : entry.FullName);
            if (directory) continue;
            if (ExcludedFile(parts)) { skipped++; continue; }
            if (entry.Length > MaxFileBytes) throw Invalid("pojedynczy plik po rozpakowaniu przekracza 32 MiB.");
            expanded += entry.Length;
            if (expanded > MaxExpandedBytes) throw Invalid("rozpakowany kod przekracza 200 MiB.");
            files.Add((entry, parts));
        }
        var first = files.FirstOrDefault().Parts?[0];
        var wrapper = first != null && !ProjectRoots.Contains(first)
            && files.All(item => item.Parts.Length > 1 && item.Parts[0] == first) ? first : null;
        var paths = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        var written = 0;
        long bytes = 0;
        foreach (var (entry, original) in files)
        {
            ct.ThrowIfCancellationRequested();
            var parts = wrapper == null ? original : original[1..];
            if (FactoryOwned(parts)) { skipped++; continue; }
            var relative = RegisterPath(parts, paths);
            var output = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await using var source = entry.Open();
            await using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                buffer.Length, FileOptions.Asynchronous);
            uint crc = uint.MaxValue;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (target.Position + read > entry.Length) throw Invalid("niezgodny rozmiar wpisu.");
                for (int i = 0; i < read; i++) crc = CrcTable[(byte)(crc ^ buffer[i])] ^ (crc >> 8);
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (target.Position != entry.Length || ~crc != entry.Crc32)
                throw Invalid("uszkodzona zawartość pliku w archiwum.");
            bytes += target.Position;
            written++;
        }
        if (bytes == 0) throw Invalid("brak niepustych plików projektu po odfiltrowaniu wpisów.");
        return new(written, skipped, bytes, wrapper);
    }

    // Bound allocations before ZipArchive materializes the entry collection.
    private static void LimitCentralDirectory(Stream file)
    {
        const int footerSize = 22;
        var tail = new byte[Math.Min(file.Length, ushort.MaxValue + footerSize)];
        file.Seek(-tail.Length, SeekOrigin.End);
        file.ReadExactly(tail);
        for (int i = tail.Length - footerSize; i >= 0; i--)
        {
            var footer = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054B50
                || BinaryPrimitives.ReadUInt16LittleEndian(footer[20..]) != footer.Length - footerSize) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]) > MaxEntries
                || BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]) > 8 * 1024 * 1024)
                throw Invalid("archiwum ma za dużo wpisów lub zbyt obszerny katalog ZIP.");
            return;
        }
        throw Invalid("nie znaleziono prawidłowego katalogu ZIP.");
    }

    private static string[] ParsePath(string path)
    {
        if (path.Length > 1024 || path.IndexOfAny(['\\', ':', '<', '>', '|', '"', '*', '?', '\uFFFD']) >= 0)
            throw Invalid("nieprawidłowa lub zbyt długa ścieżka.");
        var parts = path.Normalize(NormalizationForm.FormC).Split('/');
        if (parts.Length > 40) throw Invalid("zbyt wiele poziomów katalogów.");
        foreach (var part in parts)
        {
            var device = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.Any(char.IsControl)
                || Encoding.UTF8.GetByteCount(part) > 255 || Devices.Contains(device)
                || device.Length == 4 && device[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(device[3]))
                throw Invalid("nieprawidłowa lub zastrzeżona nazwa pliku.");
        }
        return parts;
    }

    private static string RegisterPath(string[] parts, Dictionary<string, (string Path, bool Directory)> paths)
    {
        var path = "";
        for (var i = 0; i < parts.Length; i++)
        {
            var directory = i < parts.Length - 1;
            path = i == 0 ? parts[i] : path + "/" + parts[i];
            if (!directory && i == 0 && ProjectRoots.Contains(path)
                || paths.TryGetValue(path, out var seen) && (!directory || !seen.Directory || seen.Path != path))
                throw Invalid("powtórzona nazwa lub konflikt ścieżek w archiwum.");
            paths[path] = (path, directory);
        }
        return path;
    }

    private static bool FactoryOwned(string[] parts) =>
        parts[0].Equals("goal.md", StringComparison.OrdinalIgnoreCase)
        || parts.Length > 1 && parts[0].Equals("docs", StringComparison.OrdinalIgnoreCase)
            && (FactoryDocs.Contains(parts[1]) || parts[1].StartsWith("summary-sprint", StringComparison.OrdinalIgnoreCase));

    private static bool ExcludedFile(string[] parts)
    {
        if (parts.SkipLast(1).Any(BuildDirectories.Contains)) return true;
        foreach (var name in parts)
        {
            if (Excluded.Contains(name) || ExcludedExtensions.Contains(Path.GetExtension(name))) return true;
            if ((name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                && Path.GetExtension(name).ToLowerInvariant() is not (".example" or ".sample" or ".template")) return true;
        }
        return false;
    }

    private static InvalidDataException Invalid(string reason) => new(ErrorPrefix + reason);

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        uint value = (uint)index;
        for (var i = 0; i < 8; i++) value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
        return value;
    }).ToArray();
}
