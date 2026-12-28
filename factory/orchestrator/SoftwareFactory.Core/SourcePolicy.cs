namespace SoftwareFactory.Core;

public static class SourcePolicy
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

    public static bool CanVersion(string relative) => relative.Split('/').All(IncludeName);

    private static bool IncludeName(string relative)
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
}
