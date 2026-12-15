using Microsoft.AspNetCore.Http.Features;
using SoftwareFactory.Core;
using System.Text.Json;

internal sealed record PreparedImport(string ProjectPath, ImportSummary Summary);

internal static class ImportEndpoint
{
    private const long BodyLimit = ProjectCodeImport.MaxArchiveBytes + 128 * 1024;
    private static IResult Error(int status, string message) => Results.Problem(statusCode: status, title: message);

    public static async Task<IResult> HandleAsync(HttpRequest request, FactoryStore store, CommandQueue queue, CancellationToken ct)
    {
        if (request.ContentType?.StartsWith("multipart/form-data;", StringComparison.OrdinalIgnoreCase) != true)
            return Error(415, "Wybierz archiwum ZIP do wysłania.");
        if (request.ContentLength > BodyLimit) return TooLarge();
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = BodyLimit;

        string? temp = null;
        try
        {
            var form = await request.ReadFormAsync(new FormOptions
            {
                ValueCountLimit = 5, KeyLengthLimit = 64, ValueLengthLimit = 32 * 1024,
                MultipartBodyLengthLimit = BodyLimit, MultipartHeadersLengthLimit = 4096
            }, ct);
            var name = form["name"].ToString();
            var goal = form["goal"].ToString().Trim();
            if (form["name"].Count != 1 || form["goal"].Count != 1 || name != name.Trim()
                || goal.Length is 0 or > 8000 || goal.Contains("UZUPELNIJ_CEL", StringComparison.Ordinal)
                || !bool.TryParse(form["startAfterCreate"], out var start)
                || !bool.TryParse(form["confirmExecution"], out var consent))
                return Error(400, "Sprawdź identyfikator projektu, cel (do 8000 znaków) i opcje uruchomienia.");
            try { FactoryStore.ValidateId(name); }
            catch (ArgumentException) { return Error(400, "Niepoprawny identyfikator projektu."); }
            if (start && !consent) return Error(400, "Wymagana jest zgoda na wykonanie kodu i użycie modeli.");
            if (form.Files.Count != 1 || form.Files["file"] is not { Length: > 0 } file ||
                !file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return Error(400, "Wybierz jedno niepuste archiwum ZIP.");
            if (file.Length > ProjectCodeImport.MaxArchiveBytes) return TooLarge();
            var destination = FactoryStore.SafePath(store.Root, $"projects/{name}");
            if (Path.Exists(destination)) return Error(409, "Projekt o tej nazwie już istnieje.");

            // Same filesystem as the destination, outside the project namespace.
            temp = FactoryStore.SafePath(store.Root, ".import-" + Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(temp);
            else Directory.CreateDirectory(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var input = Path.Combine(temp, "sources");
            await using var zip = file.OpenReadStream();
            var summary = await ProjectCodeImport.ExtractAsync(zip, input, ct);
            var staging = new FactoryStore(temp);
            staging.CreateProject(name, goal);
            var project = staging.ProjectPath(name);
            foreach (var source in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var target = FactoryStore.SafePath(project, Path.GetRelativePath(input, source).Replace('\\', '/'));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(source, target);
            }
            FactoryStore.AtomicWrite(Path.Combine(project, ".factory", "import.json"), JsonSerializer.Serialize(new
            {
                createdAt = DateTimeOffset.UtcNow, fileCount = summary.FileCount,
                skippedCount = summary.SkippedCount, expandedBytes = summary.ExpandedBytes
            }));
            ct.ThrowIfCancellationRequested();
            Job? job;
            try { job = queue.Submit(name, start ? "createAndStart" : "create", import: new(project, summary)); }
            catch (IOException) when (Path.Exists(destination)) { return Error(409, "Projekt o tej nazwie już istnieje."); }
            return job == null ? Error(409, "Kolejka jest zajęta. Spróbuj ponownie po zakończeniu bieżącej operacji.")
                : Results.Json(job, statusCode: StatusCodes.Status202Accepted);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413) { return TooLarge(); }
        catch (InvalidDataException ex)
        {
            return Error(400, ex.Message.StartsWith("Import ZIP: ", StringComparison.Ordinal)
                ? ex.Message : "Nie można odczytać archiwum ZIP. Sprawdź jego zawartość i format.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Error(409, "Nie udało się zapisać importu. Sprawdź nazwę projektu i dostępne miejsce na serwerze."); }
        finally
        {
            if (temp != null && Directory.Exists(temp))
            {
                try { Directory.Delete(temp, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { request.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Import").LogWarning("Nie usunięto katalogu tymczasowego importu {Directory}", Path.GetFileName(temp)); }
            }
        }
        static IResult TooLarge() => Error(413, "Rozmiar ZIP nie może przekraczać 50 MiB.");
    }

    public static string? ReadAnalysis(FactoryStore store, string name)
    {
        try
        {
            var path = FactoryStore.SafePath(store.ProjectPath(name), ".factory/import-analysis.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return null;
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("summary", out var value)
                && value.ValueKind == JsonValueKind.String && value.GetString() is { } summary)
                return FactoryDiagnostics.Clip(summary, 16000);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        return null;
    }
}
