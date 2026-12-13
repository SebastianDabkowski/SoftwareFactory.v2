using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

internal static partial class QaPreviewBootstrap
{
    // The operator cannot supply arbitrary environment names. Derive the
    // non-secret display-name key from a matching, app-scoped preview pair.
    internal static string? AdminNameKey(LocalProbeBootstrap bootstrap)
        => Regex.IsMatch(bootstrap.LoginEnvironment, @"\A[A-Z][A-Z0-9]{0,40}_BOOTSTRAP_ADMIN_EMAIL\z")
            && bootstrap.PasswordEnvironment == bootstrap.LoginEnvironment[..^5] + "PASSWORD"
            ? bootstrap.LoginEnvironment[..^5] + "NAME" : null;

    internal static bool RejectedUsername(string? reason) =>
        reason?.StartsWith("Qa blocked:", StringComparison.OrdinalIgnoreCase) == true
        && (reason.Contains("host-provided", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("test login", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("test identifier", StringComparison.OrdinalIgnoreCase))
        && (reason.Contains("not an email address", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("not a valid email address", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Podaj poprawny adres e-mail", StringComparison.OrdinalIgnoreCase));

    // Existing deployment plans may predate support for literal APP_BOOTSTRAP_EMAIL keys.
    // Only infer an unambiguous pair read by the backend. Never read credentials or .env files.
    internal static LocalProbeBootstrap? Resolve(string workspace, LocalProbeBootstrap? declared, bool emailRequired)
    {
        if (declared is not null && (!emailRequired || declared.LoginFormat is not null)) return declared;
        var backend = FactoryStore.SafePath(workspace, "src/backend");
        if (!Directory.Exists(backend)) return declared;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, MaxRecursionDepth = 10, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        var keys = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(backend, "*.cs", options))
        {
            if (Path.GetRelativePath(backend, file).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")) continue;
            var size = new FileInfo(file).Length;
            if (size > 1024 * 1024 || (bytes += size) > 16 * 1024 * 1024) return declared;
            foreach (Match match in BootstrapKey().Matches(File.ReadAllText(file)))
                keys.Add(match.Groups["key"].Value);
        }

        LocalProbeBootstrap? found = null;
        foreach (var key in keys.Where(k => k.EndsWith("_EMAIL", StringComparison.Ordinal)))
        {
            var password = key[..^5] + "PASSWORD";
            if (!keys.Contains(password)) continue;
            if (found is not null) return declared;
            found = new(key, password, declared?.DataDirectoryEnvironment) { LoginFormat = "email" };
        }
        return found ?? declared;
    }

    [GeneratedRegex("""(?:\[\s*|GetEnvironmentVariable\s*\(\s*)"(?<key>[A-Z][A-Z0-9]{0,40}_BOOTSTRAP_(?:ADMIN_)?(?:EMAIL|PASSWORD))"\s*[\]\)]""")]
    private static partial Regex BootstrapKey();
}
