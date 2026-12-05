using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SoftwareFactory.Core;

internal static class AgentModelSettingsEndpoints
{
    private const string Defaults = "defaults";
    private const int MaxIdentifierLength = 256;

    public static void Map(RouteGroupBuilder models)
    {
        models.MapGet("", IResult (FactoryStore store) =>
        {
            try
            {
                var json = File.ReadAllText(FactoryStore.SafePath(store.Root, "factory.json"));
                return Results.Ok(View(Json.Parse<FactoryOptions>(json), Revision(json)));
            }
            catch (Exception e) when (IsConfigError(e))
            { return Error(409, "Nie można odczytać konfiguracji modeli z factory.json."); }
        });

        models.MapPost("/self-fix-github", async Task<IResult> (HttpRequest request, FactoryStore store, CancellationToken ct) =>
        {
            SyncUpdate? body;
            try { body = await request.ReadFromJsonAsync<SyncUpdate>(ct); }
            catch (JsonException) { return Error(400, "Niepoprawne ustawienia synchronizacji."); }
            if (body?.Revision is not { Length: 64 } revision || !revision.All(Uri.IsHexDigit))
                return Error(400, "Wczytaj bieżące ustawienia przed zapisem.");
            ct.ThrowIfCancellationRequested();
            try { return Save(store, revision, config => config["selfFixGitHubSync"] = body.Enabled); }
            catch (Exception e) when (IsConfigError(e) || e is ArgumentException)
            { return Error(409, "Nie można zapisać ustawień synchronizacji."); }
        });

        models.MapPost("/{scope}", async Task<IResult> (string scope, HttpRequest request, FactoryStore store, CancellationToken ct) =>
        {
            var role = FactoryView.Roles.SingleOrDefault(role => role.Id == scope);
            if (role is null && scope != Defaults) return Error(404, "Nie znaleziono profilu agenta.");

            ProfileUpdate? body;
            try { body = await request.ReadFromJsonAsync<ProfileUpdate>(ct); }
            catch (JsonException) { return Error(400, "Niepoprawne dane konfiguracji modelu."); }
            if (body?.Revision is not { Length: 64 } revision || !revision.All(Uri.IsHexDigit))
                return Error(400, "Wczytaj bieżącą konfigurację modeli przed zapisem.");

            var profile = new AgentProfile(Trim(body.Provider), Trim(body.Model), Trim(body.Thinking));
            if (!ValidIdentifier(profile.Provider) || !ValidIdentifier(profile.Model))
                return Error(400, "Identyfikatory dostawcy i modelu mogą mieć do 256 znaków bez spacji i nie mogą zaczynać się od myślnika.");
            if (profile.Provider is not null && profile.Model is null)
                return Error(400, "Wpisz identyfikator modelu dla podanego dostawcy.");
            if ((profile.Thinking is not null || role is null) && !FactoryOptions.IsReasoningLevel(profile.Thinking))
                return Error(400, "Wybierz dostępny poziom rozumowania.");

            ct.ThrowIfCancellationRequested();
            try { return Save(store, role, profile, revision); }
            catch (Exception e) when (IsConfigError(e) || e is ArgumentException)
            { return Error(409, "Nie można zapisać konfiguracji modeli. Sprawdź plik factory.json i uprawnienia panelu lub spróbuj ponownie."); }
        });
    }

    private static IResult Save(FactoryStore store, string revision, Action<JsonObject> update)
    {
        var lockPath = FactoryStore.SafePath(store.Root, ".secrets/agent-model-settings.lock");
        using var configLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var path = FactoryStore.SafePath(store.Root, "factory.json");
        var json = File.ReadAllText(path);
        if (Revision(json) != revision)
            return Error(409, "Konfiguracja modeli zmieniła się od wczytania. Wczytaj ją ponownie przed zapisem.");

        var config = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
            ?? throw new InvalidDataException("Expected a JSON object in factory.json.");
        update(config);
        var updated = config.ToJsonString(Json.Options) + Environment.NewLine;
        var options = Json.Parse<FactoryOptions>(updated);
        options.Validate();
        FactoryStore.AtomicWrite(path, updated);
        return Results.Ok(View(options, Revision(updated)));
    }

    private static IResult Save(FactoryStore store, Role? role, AgentProfile profile, string revision) =>
        Save(store, revision, config =>
        {
            if (role is null)
            {
                config["provider"] = profile.Provider;
                config["model"] = profile.Model;
                config["thinking"] = profile.Thinking;
            }
            else
            {
                var profiles = config["agentProfiles"] as JsonObject;
                if (profiles is null && config.ContainsKey("agentProfiles"))
                    throw new InvalidDataException("Expected agentProfiles to be a JSON object.");
                if (profiles is null) config["agentProfiles"] = profiles = new JsonObject(config.Options);

                var key = profiles.Select(entry => entry.Key).LastOrDefault(key =>
                    Enum.TryParse<AgentRole>(key, ignoreCase: true, out var parsed) && parsed == role.Key)
                    ?? JsonNamingPolicy.CamelCase.ConvertName(role.Key.ToString());
                if (profiles[key] is not JsonObject fields) profiles[key] = fields = new JsonObject(config.Options);
                // An empty object restores inheritance and keeps any legacy key for this role stable.
                SetOverride(fields, "provider", profile.Provider);
                SetOverride(fields, "model", profile.Model);
                SetOverride(fields, "thinking", profile.Thinking);
            }
        });

    private static object View(FactoryOptions options, string revision) => new
    {
        revision,
        defaults = new AgentProfile(options.Provider, options.Model, options.Thinking),
        reasoningLevels = FactoryOptions.ReasoningLevels,
        options.SelfFixGitHubSync,
        roles = FactoryView.Roles.Select(role => new
        {
            role.Id, role.Name,
            overrides = options.AgentProfiles?.GetValueOrDefault(role.Key) ?? new AgentProfile()
        })
    };

    private static void SetOverride(JsonObject profile, string name, string? value)
    {
        if (value is null) profile.Remove(name);
        else profile[name] = value;
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool ValidIdentifier(string? value) => value is null ||
        (value.Length <= MaxIdentifierLength && value[0] != '-' && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)));
    private static string Revision(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    private static bool IsConfigError(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
    private static IResult Error(int status, string title) => Results.Problem(statusCode: status, title: title);

    private sealed record SyncUpdate([property: JsonRequired] string? Revision, [property: JsonRequired] bool Enabled);

    private sealed record ProfileUpdate(
        [property: JsonRequired] string? Revision,
        [property: JsonRequired] string? Provider,
        [property: JsonRequired] string? Model,
        [property: JsonRequired] string? Thinking);
}
