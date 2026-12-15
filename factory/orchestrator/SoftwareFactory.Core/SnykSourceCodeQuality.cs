using System.Text.Json;

namespace SoftwareFactory.Core;

internal static class SnykSourceCodeQuality
{
    public static async Task<SnykCodeReport> ScanAsync(string root, FactoryOptions options, ICommandRunner runner, SnykCredentialStore? credentials, CancellationToken ct)
    {
        if (options.CodeQuality.SnykMode == SnykMode.Disabled) return new("disabled", null, "Snyk jest wyłączony.");
        var imported = File.Exists(FactoryStore.SafePath(root, ".factory/import.json"));
        var files = WorkspaceManager.Hashes(root, null, ct).Keys;
        if (!imported && !files.Any(path => path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            return new("notApplicable", null, "Nie znaleziono kodu C# w src/.");
        DirectoryInfo? directory = null;
        try
        {
            var token = credentials?.ReadEffectiveToken() ?? SnykCredentialStore.EnvironmentToken();
            directory = Directory.CreateTempSubdirectory("sf-snyk-code-");
            var report = Path.Combine(directory.FullName, "code.sarif");
            if (imported)
            {
                // A ZIP may use any source layout. Let Snyk detect languages without sending factory history or prompts.
                var snapshot = directory.CreateSubdirectory("source").FullName;
                foreach (var path in files.Where(PlanValidator.IsImportSource))
                {
                    ct.ThrowIfCancellationRequested();
                    var target = FactoryStore.SafePath(snapshot, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(FactoryStore.SafePath(root, path), target);
                }
                root = snapshot;
            }
            string[] arguments = ["code", "test", "--sarif-file-output=" + report];
            var executable = ProcessTools.FindExecutable(options.CodeQuality.SnykExecutable);
            if (OperatingSystem.IsWindows() && Path.GetExtension(executable).Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                var js = Path.Combine(Path.GetDirectoryName(executable)!, "node_modules", "snyk", "dist", "cli", "index.js");
                if (!File.Exists(js)) return new("unavailable", null, "Nie znaleziono obsługiwanej instalacji Snyk CLI.");
                executable = options.NodeExecutable; arguments = [js, .. arguments];
            }
            var environment = token is null ? null : new Dictionary<string, string> { ["SNYK_TOKEN"] = token };
            var result = await runner.RunAsync(new(executable, arguments, TimeoutSeconds: options.CodeQuality.SnykTimeoutSeconds, RequireCleanExit: true), root, ct, environment);
            if (result.ExitCode is not (0 or 1)) return new("error", result.ExitCode, "Snyk Code nie ukończył skanu. Sprawdź dostęp Snyk Code, uwierzytelnienie i sieć.");
            if (!File.Exists(report)) return result.ExitCode == 0 ? new("clean", 0, "Snyk Code zakończył skan bez wykrytych podatności.") : new("error", 1, "Brak raportu Snyk Code z wynikami.");
            if (new FileInfo(report).Length > 32 * 1024 * 1024) return new("error", result.ExitCode, "Raport Snyk Code przekracza 32 MiB.");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(report, ct));
            if (!document.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array || runs.GetArrayLength() == 0)
                return new("error", result.ExitCode, "Niepełny raport SARIF Snyk Code.");
            var results = new List<SnykCodeFinding>();
            foreach (var run in runs.EnumerateArray())
            {
                if (!run.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array)
                    return new("error", result.ExitCode, "Niepełny raport SARIF Snyk Code.");
                foreach (var item in items.EnumerateArray())
                {
                    var id = Text(item, "ruleId");
                    if (id.Length == 0) return new("error", result.ExitCode, "Niepoprawny wynik Snyk Code.");
                    var message = item.TryGetProperty("message", out var msg) ? Text(msg, "text") : "";
                    var level = Text(item, "level");
                    string? file = null; int? line = null;
                    if (item.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array && locations.GetArrayLength() > 0
                        && locations[0].TryGetProperty("physicalLocation", out var physical))
                    {
                        if (physical.TryGetProperty("artifactLocation", out var artifact))
                        {
                            var uri = Text(artifact, "uri");
                            try
                            {
                                var relative = Uri.UnescapeDataString(uri).Replace('\\', '/');
                                _ = FactoryStore.SafePath(root, relative);
                                if (!string.IsNullOrEmpty(relative)) file = relative;
                            }
                            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException) { }
                        }
                        if (physical.TryGetProperty("region", out var region) && region.TryGetProperty("startLine", out var startLine)
                            && startLine.TryGetInt32(out var value) && value > 0) line = value;
                    }
                    results.Add(new(id, level, message, file, line));
                }
            }
            if ((result.ExitCode == 0) != (results.Count == 0)) return new("error", result.ExitCode, "Wynik Snyk Code jest niespójny z raportem.");
            return new(results.Count == 0 ? "clean" : "findings", result.ExitCode,
                $"Snyk Code przeanalizował kod projektu: {results.Count} zgłoszeń. Wyniki mogą obejmować także inne obsługiwane języki.", results.Count, results.Take(100).ToArray());
        }
        catch (FileNotFoundException) { return new("unavailable", null, "Nie znaleziono Snyk CLI."); }
        catch (TimeoutException) { return new("error", null, "Snyk Code przekroczył limit czasu."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception || SnykCredentialStore.IsStorageError(ex))
        { return new("error", null, "Nie można wykonać Snyk Code lub odczytać raportu."); }
        finally { try { directory?.Delete(true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
    private static string Text(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        ? new string(value.GetString()!.Where(c => !char.IsControl(c)).Take(500).ToArray()) : "";
}
