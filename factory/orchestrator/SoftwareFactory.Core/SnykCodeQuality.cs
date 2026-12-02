using System.Text.Json;

namespace SoftwareFactory.Core;

internal static class SnykCodeQuality
{
    public static async Task<SnykReport> ScanAsync(string root, FactoryOptions options, ICommandRunner runner,
        SnykCredentialStore? credentials, CancellationToken ct)
    {
        var settings = options.CodeQuality;
        if (settings.SnykMode == SnykMode.Disabled) return new("disabled", null, "Snyk wyłączony w factory.json.");
        string? token;
        try { token = credentials?.ReadEffectiveToken() ?? SnykCredentialStore.EnvironmentToken(); }
        catch (Exception ex) when (SnykCredentialStore.IsStorageError(ex))
        {
            return new("error", null, "Nie można odczytać tokena zapisanego dla fabryki. Zapisz go ponownie w Ustawieniach panelu lub ustaw SNYK_TOKEN.");
        }
        DirectoryInfo? directory = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            directory = Directory.CreateTempSubdirectory("sf-snyk-");
            var file = Path.Combine(directory.FullName, "result.json");
            string[] arguments = ["test", "--all-projects", "--fail-fast", "--detection-depth=8",
                "--exclude=node_modules,bin,obj,dist,.factory,.git,.artifacts,test-results,playwright-report", "--json-file-output=" + file];
            var cli = ProcessTools.FindExecutable(settings.SnykExecutable);
            if (OperatingSystem.IsWindows() && Path.GetExtension(cli).Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                // Resolve the official npm wrapper without executing project arguments via cmd.exe.
                var js = Path.Combine(Path.GetDirectoryName(cli)!, "node_modules", "snyk", "dist", "cli", "index.js");
                if (!File.Exists(js)) return new("unavailable", null, "Użyj samodzielnego snyk.exe lub oficjalnej instalacji npm pakietu snyk.");
                cli = options.NodeExecutable;
                arguments = [js, .. arguments];
            }
            var environment = token is null ? null : new Dictionary<string, string> { ["SNYK_TOKEN"] = token };
            var result = await runner.RunAsync(new(cli, arguments, TimeoutSeconds: settings.SnykTimeoutSeconds, RequireCleanExit: true), root, ct, environment);
            if (result.ExitCode == 3) return new("noProjects", 3, "Snyk nie wykrył obsługiwanego manifestu zależności.");
            if (result.ExitCode is not (0 or 1)) return new("error", result.ExitCode,
                "Nie ukończono skanu. Sprawdź uwierzytelnienie Snyk, lockfile, sieć i konfigurację organizacji.");
            if (!File.Exists(file) || new FileInfo(file).Length > 32 * 1024 * 1024)
                return new("error", result.ExitCode, "Brak raportu JSON Snyk lub raport przekracza 32 MiB.");
            await using var stream = File.OpenRead(file);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return ReadResult(document.RootElement, result.ExitCode, root);
        }
        catch (FileNotFoundException) { return new("unavailable", null, "Nie znaleziono Snyk CLI. Zainstaluj snyk i skonfiguruj SNYK_TOKEN lub snyk auth."); }
        catch (TimeoutException) { return new("error", null, "Skan Snyk przekroczył limit czasu."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        { return new("error", null, "Nie można uruchomić Snyk lub odczytać raportu JSON."); }
        finally
        {
            try { directory?.Delete(true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Best effort for an owned temporary output. */ }
        }
    }

    private static SnykReport ReadResult(JsonElement data, int exitCode, string root)
    {
        JsonElement[] projects = data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().ToArray() : [data];
        if (projects.Length == 0 || projects.Any(p => p.ValueKind != JsonValueKind.Object || p.TryGetProperty("error", out _)
                || !p.TryGetProperty("vulnerabilities", out var v) || v.ValueKind != JsonValueKind.Array))
            return new("error", exitCode, "Niepełny raport JSON Snyk lub co najmniej jeden projekt nie został przeskanowany.");
        var rows = new List<SnykScannedProject>(projects.Length);
        var uniqueFindings = new HashSet<SnykFinding>();
        foreach (var project in projects)
        {
            var projectFindings = new HashSet<SnykFinding>();
            foreach (var vulnerability in project.GetProperty("vulnerabilities").EnumerateArray())
            {
                if (vulnerability.ValueKind != JsonValueKind.Object || Text(vulnerability, "id") is not { Length: > 0 } id)
                    return new("error", exitCode, "Snyk zwrócił niepoprawne rekordy podatności.");
                projectFindings.Add(new(id, Text(vulnerability, "title"), Text(vulnerability, "severity").Trim().ToLowerInvariant(), Text(vulnerability, "packageName")));
            }
            uniqueFindings.UnionWith(projectFindings);
            var manifest = RelativeManifest(project, root);
            var name = Text(project, "projectName").Trim();
            if (name.Length == 0 || Path.IsPathRooted(name)) name = manifest ?? $"Manifest {rows.Count + 1}";
            rows.Add(new(name, name == manifest ? null : manifest, SnykSeverityCounts.Count(projectFindings)));
        }
        var findingCount = uniqueFindings.Count;
        var clean = exitCode == 0 && findingCount == 0 && projects.All(p => !p.TryGetProperty("ok", out var ok) || ok.ValueKind == JsonValueKind.True);
        if (!clean && findingCount == 0) return new("error", exitCode, "Snyk nie zwrócił weryfikowalnej listy zgłoszonych problemów.");
        var examples = uniqueFindings.OrderByDescending(v => v.Severity switch { "critical" => 4, "high" => 3, "medium" => 2, "low" => 1, _ => 0 })
            .ThenBy(v => v.Id, StringComparer.Ordinal).Take(100).ToArray();
        return new(clean ? "clean" : "findings", exitCode, clean
            ? $"Snyk przeskanował {rows.Count} manifest(ów) bez zgłoszonych podatności."
            : $"Snyk: {findingCount} odrębnych zgłoszeń dla {rows.Count} manifestu(ów).", findingCount, examples)
        {
            SeverityTotals = SnykSeverityCounts.Count(uniqueFindings),
            ScannedProjects = rows
        };
    }

    private static string? RelativeManifest(JsonElement project, string root)
    {
        foreach (var field in new[] { "displayTargetFile", "targetFile" })
        {
            var target = Text(project, field).Trim().Replace('\\', '/');
            if (target.Length == 0) continue;
            try
            {
                var scanDirectory = Text(project, "path");
                var basePath = !target.Contains('/') && Path.IsPathFullyQualified(scanDirectory) ? scanDirectory : root;
                var full = Path.GetFullPath(target, basePath);
                var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (relative is not ("." or "..") && !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    return relative;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            { /* Metadata is optional; never expose absolute paths outside the scan. */ }
        }
        return null;
    }

    private static string Text(JsonElement obj, string property) => obj.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String
        ? new string(element.GetString()!.Where(c => !char.IsControl(c)).Take(300).ToArray()) : "";
}
