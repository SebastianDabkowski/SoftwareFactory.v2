using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SoftwareFactory.Core;

internal static class PublicOriginSettingsEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("", IResult (FactoryStore store) =>
        {
            try { return View(File.ReadAllText(FactoryStore.SafePath(store.Root, "factory.json"))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            { return Results.Problem(statusCode: 409, title: "Nie można odczytać ustawień adresu aplikacji."); }
        });
        group.MapPost("", async Task<IResult> (HttpRequest request, FactoryStore store, CancellationToken ct) =>
        {
            OriginUpdate? input;
            try { input = await request.ReadFromJsonAsync<OriginUpdate>(ct); }
            catch (JsonException) { return Results.Problem(statusCode: 400, title: "Niepoprawne dane żądania."); }
            if (input?.Revision is not { Length: 64 } revision || !revision.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(input.Origin) || input.Origin.Length > 2048)
                return Results.Problem(statusCode: 400, title: "Wpisz adres aplikacji i wczytaj bieżące ustawienia.");
            string normalized;
            try { normalized = QaPublicAddress.Create(input.Origin.Trim(), null, "validation").GetLeftPart(UriPartial.Authority); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
            { return Results.Problem(statusCode: 400, title: "Wpisz adres HTTPS bez ścieżki, loginu i parametrów, np. https://factory.example.com."); }
            ct.ThrowIfCancellationRequested();
            try
            {
                var lockPath = FactoryStore.SafePath(store.Root, ".secrets/agent-model-settings.lock");
                Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
                using var configLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var path = FactoryStore.SafePath(store.Root, "factory.json");
                var current = File.ReadAllText(path);
                if (Revision(current) != revision) return Results.Problem(statusCode: 409, title: "Ustawienia zmieniły się od wczytania. Odśwież stronę i spróbuj ponownie.");
                var config = JsonNode.Parse(current, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
                    ?? throw new InvalidDataException("Invalid factory configuration.");
                config["publicAppOrigin"] = normalized;
                var updated = config.ToJsonString(Json.Options) + Environment.NewLine;
                Json.Parse<FactoryOptions>(updated).Validate();
                FactoryStore.AtomicWrite(path, updated);
                return View(updated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            { return Results.Problem(statusCode: 409, title: "Nie można zapisać ustawień adresu aplikacji."); }
        });
    }

    private static IResult View(string json)
    {
        var configured = Json.Parse<FactoryOptions>(json).PublicAppOrigin;
        var fallback = Environment.GetEnvironmentVariable("FACTORY_PUBLIC_ORIGIN");
        var value = string.IsNullOrWhiteSpace(configured) ? fallback : configured;
        string? origin = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            try { origin = QaPublicAddress.Create(configured, fallback, "validation").GetLeftPart(UriPartial.Authority); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException) { }
        }
        return Results.Ok(new { revision = Revision(json), origin, source = !string.IsNullOrWhiteSpace(configured) ? "settings" : origin is null ? "none" : "environment" });
    }
    private static string Revision(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    private sealed record OriginUpdate(string? Revision, string? Origin);
}
