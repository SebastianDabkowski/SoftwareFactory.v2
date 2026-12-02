using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public sealed record SnykCredentialStatus(bool Saved, bool SavedReadable, string Source);

/// <summary>Factory-wide Snyk credentials. Never included in settings JSON, project state or command arguments.</summary>
public sealed class SnykCredentialStore(FactoryStore store)
{
    public const int MaxTokenLength = 2048;
    private const string DirectoryPath = ".secrets";
    private const string TokenPath = DirectoryPath + "/snyk-token";
    private const UnixFileMode FileModeOwner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryModeOwner = FileModeOwner | UnixFileMode.UserExecute;
    private static readonly byte[] Purpose = "SoftwareFactory.v2/Snyk/v1"u8.ToArray();

    public SnykCredentialStatus GetStatus()
    {
        var environment = EnvironmentToken() is not null;
        try
        {
            var saved = ReadSavedToken() is not null;
            return new(saved, saved, environment ? "environment" : saved ? "factory" : "cli");
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return new(true, false, environment ? "environment" : "unreadable");
        }
    }

    public static bool IsValidToken(string? token) => token is { Length: >= 1 and <= MaxTokenLength }
        && token.All(c => c is >= '!' and <= '~');

    public void SaveToken(string token)
    {
        if (!IsValidToken(token)) throw new ArgumentException("Invalid Snyk token format.");
        var directory = FactoryStore.SafePath(store.Root, DirectoryPath);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, DirectoryModeOwner);
        var destination = FactoryStore.SafePath(store.Root, TokenPath);
        if (!OperatingSystem.IsWindows()) EnsurePrivate(directory, DirectoryModeOwner);
        var tmp = FactoryStore.SafePath(store.Root, $"{DirectoryPath}/snyk-{Guid.NewGuid():N}.tmp");
        var plaintext = Encoding.UTF8.GetBytes(token);
        try
        {
            var stored = OperatingSystem.IsWindows() ? ProtectedData.Protect(plaintext, Purpose, DataProtectionScope.CurrentUser) : plaintext;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileModeOwner;
            using (var stream = new FileStream(tmp, options)) stream.Write(stored);
            File.Move(tmp, destination, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public void RemoveToken()
    {
        try { File.Delete(FactoryStore.SafePath(store.Root, TokenPath)); }
        catch (DirectoryNotFoundException) { /* Already absent. */ }
    }

    internal string? ReadEffectiveToken() => EnvironmentToken() ?? ReadSavedToken();

    internal static string? EnvironmentToken() => Environment.GetEnvironmentVariable("SNYK_TOKEN") is { Length: > 0 } value ? value : null;

    internal static bool IsStorageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException;

    private string? ReadSavedToken()
    {
        var file = FactoryStore.SafePath(store.Root, TokenPath);
        if (!Path.Exists(file)) return null;
        if (!OperatingSystem.IsWindows())
        {
            EnsurePrivate(Path.GetDirectoryName(file)!, DirectoryModeOwner);
            EnsurePrivate(file, FileModeOwner);
        }
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 16 * 1024) throw new InvalidDataException("Invalid saved Snyk credential.");
            var stored = new byte[stream.Length];
            stream.ReadExactly(stored);
            var plaintext = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(stored, Purpose, DataProtectionScope.CurrentUser) : stored;
            try
            {
                var token = Encoding.UTF8.GetString(plaintext);
                if (!IsValidToken(token)) throw new InvalidDataException("Invalid saved Snyk credential.");
                return token;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (FileNotFoundException) { return null; } // Concurrent removal is allowed during a settings read.
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void EnsurePrivate(string path, UnixFileMode allowed)
    {
        if ((File.GetUnixFileMode(path) & ~allowed) != 0)
            throw new UnauthorizedAccessException("Snyk credential storage must be restricted to the operator account.");
    }
}
