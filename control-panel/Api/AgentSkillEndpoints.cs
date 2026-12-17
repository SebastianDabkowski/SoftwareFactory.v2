using System.Text.Json;
using System.Text.Json.Serialization;
using SoftwareFactory.Core;

internal static class AgentSkillEndpoints
{
    private sealed record Change([property: JsonRequired] string Revision, [property: JsonRequired] string Name, AgentSkill? Skill);

    public static void Map(RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "private, no-store";
            if (HttpMethods.IsPost(http.Request.Method) &&
                (http.Request.Headers["X-Factory-Request"] != "1" || !http.Request.HasJsonContentType()))
                return Error(403, "Zapis wymaga żądania JSON z panelu.");
            try { return await next(context); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            { return Error(409, "Nie udało się odczytać lub zapisać biblioteki. Sprawdź uprawnienia i odśwież widok."); }
        });
        group.MapGet("", (FactoryStore store) => View(AgentSkills.Read(store.Root)));
        group.MapPost("/{action}", async Task<IResult> (string action, HttpRequest request, FactoryStore store, CancellationToken ct) =>
        {
            if (action is not ("create" or "update" or "remove")) return Results.NotFound();
            Change? body;
            try { body = await request.ReadFromJsonAsync<Change>(ct); }
            catch (JsonException) { return Error(400, "Nieprawidłowa treść żądania."); }
            if (body is null || string.IsNullOrEmpty(body.Name) || string.IsNullOrEmpty(body.Revision))
                return Error(400, "Brak nazwy lub wersji biblioteki.");
            try
            {
                var result = AgentSkills.Save(store.Root, body.Revision, action, body.Name, body.Skill);
                return result is null ? Error(409, "Biblioteka została zmieniona. Wczytaj ją ponownie przed zapisem.") : View(result);
            }
            catch (ArgumentException e) { return Error(400, e.Message); }
        });
    }

    private static IResult Error(int status, string message) => Results.Problem(statusCode: status, title: message);
    private static IResult View(AgentSkills catalog) => Results.Ok(new
    {
        catalog.Revision, catalog.Items, roles = FactoryView.Roles.Select(role => new { role.Id, role.Name })
    });
}
