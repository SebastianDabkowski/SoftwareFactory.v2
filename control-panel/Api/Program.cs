using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using SoftwareFactory.Core;

var builder = WebApplication.CreateBuilder(args);
var root = Path.GetFullPath(Environment.GetEnvironmentVariable("FACTORY_ROOT")
    ?? throw new InvalidOperationException("Set FACTORY_ROOT to the v2 factory data directory (containing factory.json)."));
if (!File.Exists(FactoryStore.SafePath(root, "factory.json")) || !Directory.Exists(FactoryStore.SafePath(root, "projects")))
    throw new InvalidOperationException("FACTORY_ROOT is not an initialized v2 factory.");
var accounts = new PanelAccounts(root);
var maintenance = args is ["--initialize-accounts"] or ["--reset-admin-password"] or ["--reset-invite"];
var cli = Environment.GetEnvironmentVariable("FACTORY_CLI_DLL") is { Length: > 0 } configured ? Path.GetFullPath(configured) : null;
if (!maintenance && cli is not null && (!File.Exists(cli) || Path.GetFileName(cli) != "SoftwareFactory.Cli.dll"))
    throw new InvalidOperationException("FACTORY_CLI_DLL must point to an existing SoftwareFactory.Cli.dll.");
var bootstrap = accounts.Initialize();
if (bootstrap is not null)
{
    Console.WriteLine($"Initial administrator: admin\nAdmin password: {bootstrap.AdminPassword}\nOne-time registration code: {bootstrap.InviteCode}");
    Console.WriteLine("Save these credentials securely. The panel will not display them on subsequent starts.");
}
else if (args is ["--reset-admin-password"]) Console.WriteLine($"New admin password: {accounts.ResetAdminPassword()}");
else if (args is ["--reset-invite"]) Console.WriteLine($"One-time registration code: {accounts.RotateInvite()}");
else if (maintenance) Console.WriteLine("Panel accounts are already initialized.");
if (maintenance) return;
var portValue = Environment.GetEnvironmentVariable("FACTORY_PANEL_PORT") ?? "5097";
if (!int.TryParse(portValue, out var port) || port is < 1024 or > 65535)
    throw new InvalidOperationException("FACTORY_PANEL_PORT must be in the range 1024–65535.");
// This application is intended for local use or an SSH tunnel, never a public listener.
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, port);
    options.Limits.MaxRequestBodySize = 64 * 1024;
    options.AddServerHeader = false;
});
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));
builder.Services.AddSingleton(accounts);
builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("credentials", limits =>
    {
        limits.PermitLimit = 20;
        limits.Window = TimeSpan.FromMinutes(1);
        limits.QueueLimit = 0;
        limits.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
    ProjectCodeArchive.ConfigureLimits(options);
    options.AddConcurrencyLimiter("code-import", limits => { limits.PermitLimit = 2; limits.QueueLimit = 0; });
    options.OnRejected = async (ctx, _) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "60";
        await Error(429, "Za dużo prób. Spróbuj ponownie za minutę.").ExecuteAsync(ctx.HttpContext);
    };
});
builder.Services.AddSingleton(new FactoryStore(root));
builder.Services.AddSingleton<FactoryView>();
builder.Services.AddSingleton<AgentEvalDashboard>();
builder.Services.AddSingleton<ProjectUsage>();
builder.Services.AddSingleton<ProjectDiskUsage>();
builder.Services.AddSingleton<ServerMetrics>();
builder.Services.AddSingleton<ScopeApproval>();
builder.Services.AddSingleton<WorkspaceCleanup>();
builder.Services.AddSingleton<ProjectDeletion>();
var selfFixDirectory = Environment.GetEnvironmentVariable("FACTORY_SELF_FIX_STATE");
builder.Services.AddSingleton(sp => new CommandQueue(cli, sp.GetRequiredService<FactoryStore>(),
    sp.GetRequiredService<ILogger<CommandQueue>>(), selfFixDirectory,
    Environment.GetEnvironmentVariable("FACTORY_AUTO_RUNTIME_REPAIR") == "1"));
builder.Services.AddHostedService<RuntimeRepairMonitor>();
builder.Services.AddHostedService<ProjectNeedMonitor>();
builder.Services.AddHostedService(sp => new InterruptedRunMonitor(sp.GetRequiredService<FactoryStore>(), sp.GetRequiredService<CommandQueue>(), cli is not null && Environment.GetEnvironmentVariable("FACTORY_AUTO_RECOVERY") != "0", sp.GetRequiredService<ILogger<InterruptedRunMonitor>>()));
if (cli is not null && selfFixDirectory is not null)
    builder.Services.AddHostedService(sp => new SelfFixResumeMonitor(
        sp.GetRequiredService<FactoryStore>(), sp.GetRequiredService<CommandQueue>(),
        Path.Combine(selfFixDirectory, "resume"), sp.GetRequiredService<ILogger<SelfFixResumeMonitor>>()));
var app = builder.Build();
app.UseExceptionHandler(config => config.Run(context => Results.Problem(statusCode: 500, title: "Błąd panelu. Sprawdź logi serwera.").ExecuteAsync(context)));
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost")
        || context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.Use((HttpContext context, RequestDelegate next) => PanelAuth.Guard(context, next, accounts));
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();
var api = app.MapGroup("/api");
PanelAuth.Map(api);
api.MapGet("/health", () => Results.Ok(new { status = "ok" }));
api.MapGet("/server-metrics", (ServerMetrics metrics) => Results.Ok(metrics.Sample()));
api.MapGet("/self-fix/history", () => Results.Ok(FactoryView.ReadSelfFixHistory()));
AgentEvalDashboard.Map(api);
api.MapGet("/overview", async (FactoryView view, CancellationToken ct) =>
    Results.Ok(await view.OverviewAsync(cli is not null, ct)));
api.MapGet("/settings/snyk", (HttpContext context, FactoryStore store) =>
{
    if (PanelAuth.Current(context)?.Account.IsAdmin != true) return Error(403, "Wymagane jest konto administratora.");
    try { return Results.Ok(SnykSettings(store, ReadQualitySettings(store))); }
    catch (Exception e) when (IsSettingsError(e)) { return Error(409, "Nie można odczytać ustawień fabryki."); }
});
api.MapPost("/settings/snyk", async (HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (PanelAuth.Current(request.HttpContext)?.Account.IsAdmin != true) return Error(403, "Wymagane jest konto administratora.");
    SnykSettingsRequest? body;
    try { body = await request.ReadFromJsonAsync<SnykSettingsRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane żądania."); }
    if (body is null || (body.Remove ? body.Token is not null : !SnykCredentialStore.IsValidToken(body.Token)))
        return Error(400, "Podaj poprawny token Snyk albo wybierz usunięcie zapisanego tokena.");
    try
    {
        var options = ReadQualitySettings(store);
        var credentials = new SnykCredentialStore(store);
        if (body.Remove) credentials.RemoveToken();
        else credentials.SaveToken(body.Token!);
        return Results.Ok(SnykSettings(store, options));
    }
    catch (Exception e) when (IsSettingsError(e))
    { return Error(409, "Nie można zmienić tokena Snyk. Sprawdź konto i uprawnienia procesu panelu."); }
});
api.MapGet("/projects/{name}", async (string name, FactoryView view, CancellationToken ct) =>
{
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    try { return Results.Ok(await view.ProjectAsync(name, ct)); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
});

api.MapGet("/projects/{name}/disk-usage", async (string name, ProjectDiskUsage disk, CancellationToken ct) =>
{
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    try { return Results.Ok(await disk.ReadAsync(name, ct)); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
    { return Error(404, "Nie znaleziono projektu."); }
    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
        or TimeoutException or System.ComponentModel.Win32Exception)
    { return Error(503, "Nie udało się zmierzyć miejsca na dysku."); }
});

ProjectCodeArchive.Map(api);

api.MapPost("/projects/{name}/display-name", async (string name, HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (PanelAuth.Current(request.HttpContext)?.Account.IsAdmin != true) return Error(403, "Wymagane jest konto administratora.");
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowy identyfikator projektu.");
    if (request.ContentLength > 4096) return Error(413, "Nazwa projektu jest za długa.");
    try
    {
        var body = await request.ReadFromJsonAsync<ProjectDisplayNameRequest>(ct);
        var displayName = body?.DisplayName?.Trim() ?? "";
        if (!ProjectDisplayName.IsValid(displayName))
            return Error(400, $"Podaj nazwę projektu od 1 do {ProjectDisplayName.MaxLength} znaków w jednej linii.");
        using var guard = store.HoldProjectPath(name);
        var state = store.Load(name);
        ProjectDisplayName.Save(store, state.Name, displayName);
        return Results.Ok(new { displayName });
    }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane żądania."); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
    { return Error(409, "Nie udało się zapisać nazwy projektu."); }
});

api.MapGet("/projects/{name}/stage-admin", (string name, HttpContext context, FactoryStore store) =>
{
    if (PanelAuth.Current(context)?.Account.IsAdmin != true) return Error(403, "Wymagane jest konto administratora.");
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    try
    {
        var state = store.Load(name);
        var stageId = context.Request.Query["environment"] == "stage"
            ? new StageRuntimeStateStore(store).Read(name)?.Runtime.ReleaseId : null;
        var plan = stageId is not null ? StageReleaseSnapshots.ReadPlan(store, name, stageId) : state.Deployment.Plan;
        if (plan?.ProbeBootstrap is not { } bootstrap) return Error(404, "Projekt nie deklaruje automatycznego konta administratora.");
        var credentials = new StageAdminCredentialStore(store).Read(name)?.ForBootstrap(bootstrap);
        return credentials is null ? Error(404, "Dane zostaną wygenerowane przy uruchomieniu aplikacji.") : Results.Ok(credentials);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.Cryptography.CryptographicException)
    { return Error(409, "Nie można odczytać danych konta testowego."); }
});

api.MapPost("/projects/{name}/design-answer", async (string name, HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    DesignAnswerRequest? body;
    try { body = await request.ReadFromJsonAsync<DesignAnswerRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane JSON."); }
    if (body?.RequestId is not { } id || !Guid.TryParseExact(id, "N", out _))
        return Error(400, "Brak poprawnego identyfikatora pytania.");
    if (body.Answer?.Trim() is not { Length: > 0 and <= 2000 } answer)
        return Error(400, "Podaj odpowiedź o długości do 2000 znaków.");
    try
    {
        store.AnswerDesign(name, id, answer);
        return Results.Ok(new { saved = true });
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (InvalidOperationException) { return Error(409, "Pytanie jest już nieaktualne. Odśwież projekt."); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
    { return Error(409, "Nie można teraz zapisać odpowiedzi. Sprawdź, czy projekt jest wolny, i spróbuj ponownie."); }
});

api.MapPost("/projects/{name}/needs", async (string name, HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    try
    {
        var body = await request.ReadFromJsonAsync<ProjectNeedRequest>(ct);
        var item = ProjectNeeds.Submit(store, name, body?.Description);
        return Results.Json(new { item.Id }, statusCode: StatusCodes.Status201Created);
    }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane potrzeby."); }
    catch (ArgumentException e) { return Error(400, e.Message); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
    { return Error(409, e.Message.StartsWith("Skrzynka", StringComparison.Ordinal) || e.Message.StartsWith("Zmieniono", StringComparison.Ordinal)
        ? e.Message : "Nie można teraz zlecić analizy potrzeby. Odśwież projekt i spróbuj ponownie."); }
});

api.MapPost("/projects/{name}/feedback", async (string name, HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    // The upload allowance is local to this endpoint and only applies after authorization.
    const int maxBase64Length = (PanelFeedback.MaxImageBytes + 2) / 3 * 4;
    const int bodyLimit = maxBase64Length + 32 * 1024;
    if (request.ContentLength > bodyLimit) return Error(413, "Zrzut ekranu może mieć do 2 MiB.");
    if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        size.MaxRequestBodySize = bodyLimit;
    try
    {
        var body = await request.ReadFromJsonAsync<FeedbackRequest>(ct);
        if (body?.Kind is not ("task" or "bug")) return Error(400, "Wybierz zadanie lub błąd.");
        byte[]? image = null;
        if (body.Screenshot is { } screenshot)
        {
            if (!body.ConfirmImageSharing || screenshot.Data is not { Length: > 0 and <= maxBase64Length }
                || screenshot.MimeType is not ("image/png" or "image/jpeg"))
                return Error(400, "Dołącz PNG lub JPEG do 2 MiB i potwierdź przekazanie obrazu agentom.");
            image = Convert.FromBase64String(screenshot.Data);
        }
        var item = body.Kind == "bug"
            ? OwnerBugStart.Submit(store, name, body.Title, body.Description, body.Screenshot?.MimeType, image)
            : new FeedbackInbox(store).Submit(name, body.Kind, body.Title, body.Description, body.Screenshot?.MimeType, image);
        return Results.Json(item, statusCode: StatusCodes.Status201Created);
    }
    catch (BadHttpRequestException e) when (e.StatusCode == 413) { return Error(413, "Zrzut ekranu może mieć do 2 MiB."); }
    catch (Exception e) when (e is System.Text.Json.JsonException or FormatException) { return Error(400, "Niepoprawne dane zgłoszenia lub obrazu."); }
    catch (ArgumentException e) { return Error(400, e.Message); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (InvalidDataException) { return Error(409, "Nie można zapisać zgłoszenia. Sprawdź stan projektu i plik docs/feedback.md."); }
    catch (IOException e) { return Error(409, e.Message.StartsWith("Skrzynka", StringComparison.Ordinal) || e.Message.StartsWith("Zmieniono", StringComparison.Ordinal)
        ? e.Message : "Nie zapisano zgłoszenia. Sprawdź plik docs/feedback.md lub spróbuj ponownie."); }
});

api.MapPost("/projects/{name}/tickets/{ticket}/comments", async (string name, string ticket, HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name) || !ValidId(ticket)) return Error(400, "Nieprawidłowy identyfikator projektu lub zadania.");
    if (request.ContentLength > 16 * 1024) return Error(413, "Komentarz jest zbyt długi.");
    try
    {
        var body = await request.ReadFromJsonAsync<TicketCommentRequest>(ct);
        var text = body?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 3000) return Error(400, "Podaj komentarz do 3000 znaków.");
        var state = store.Load(name);
        var inbox = new FeedbackInbox(store);
        var entries = inbox.Submissions(state);
        var board = ProjectBoard.Build(state, entries, new Dictionary<string, UsageTotals>(), new Dictionary<string, UsageTotals>());
        var card = board.Cards.SingleOrDefault(item => item.Id == ticket);
        if (card is null) return Error(404, "Nie znaleziono zadania lub błędu.");
        var original = board.Submissions.FirstOrDefault(item => card.SubmissionIds.Contains(item.Id));
        var question = original?.Outcome == FeedbackOutcome.NeedsClarification ? original.Reason : null;
        var context = $"{card.Title}\n{card.Description ?? original?.Description}\nPytanie agenta: {question}";
        if (context.Length > 6000) context = context[..6000];
        var item = inbox.Submit(name, card.Kind, card.Title.Length > 140 ? card.Title[..140] : card.Title, text, null, null, card.Id, context);
        return Results.Json(new { item.Id }, statusCode: StatusCodes.Status201Created);
    }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane komentarza."); }
    catch (ArgumentException e) { return Error(400, e.Message); }
    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
    { return Error(409, "Nie udało się zapisać komentarza. Spróbuj ponownie."); }
});

api.MapGet("/projects/{name}/workspaces/cleanup", (string name, WorkspaceCleanup cleanup, CommandQueue queue, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    return CleanupResponse(name, queue, () => cleanup.Preview(name, ct));
});
api.MapPost("/projects/{name}/workspaces/cleanup", async (string name, HttpRequest request, WorkspaceCleanup cleanup, CommandQueue queue, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    CleanupRequest? body;
    try { body = await request.ReadFromJsonAsync<CleanupRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane JSON."); }
    if (body is not { ConfirmDelete: true, PreviewId: { Length: 64 } previewId } || !previewId.All(Uri.IsHexDigit))
        return Error(400, "Najpierw otwórz podgląd i potwierdź trwałe usunięcie starych prób.");
    ct.ThrowIfCancellationRequested();
    return CleanupResponse(name, queue, () => cleanup.Clean(name, previewId));
});

api.MapGet("/projects/{name}/sprints/{sprintId}/diagnostics", async (string name, string sprintId, FactoryView view, CancellationToken ct) =>
{
    if (!ValidId(name) || !ValidId(sprintId)) return Error(400, "Nieprawidłowy identyfikator projektu lub sprintu.");
    try
    {
        var attempts = await view.SprintAttemptsAsync(name, sprintId, ct);
        return attempts is null ? Error(404, "Nie znaleziono sprintu.") : Results.Ok(attempts);
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
});

api.MapGet("/projects/{name}/code-quality", (string name, FactoryStore store) => QualityReportFile(store, name, null));
api.MapGet("/projects/{name}/fitness", (string name, FactoryStore store) => FitnessFile(store, name, false));
api.MapGet("/projects/{name}/fitness-policy", (string name, FactoryStore store) => FitnessFile(store, name, true));
api.MapGet("/projects/{name}/domain-glossary", (string name, FactoryStore store) => GlossaryFile(store, name));
api.MapGet("/projects/{name}/tasks/{taskId}/code-quality", (string name, string taskId, FactoryStore store) => QualityReportFile(store, name, taskId));

api.MapGet("/projects/{name}/tasks/{taskId}/scope-review", async (string name, string taskId, ScopeApproval scope, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name) || !ValidId(taskId)) return Error(400, "Nieprawidłowy identyfikator projektu lub zadania.");
    return await ScopeResult(() => scope.PreviewAsync(name, taskId, ct));
});
api.MapPost("/projects/{name}/tasks/{taskId}/scope-review", async (string name, string taskId, HttpRequest request,
    ScopeApproval scope, CommandQueue queue, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name) || !ValidId(taskId)) return Error(400, "Nieprawidłowy identyfikator projektu lub zadania.");
    ScopeRequest? body;
    try { body = await request.ReadFromJsonAsync<ScopeRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane JSON."); }
    if (body is not { ConfirmScope: true, RequestId: { } requestId } || !Guid.TryParseExact(requestId, "N", out _))
        return Error(400, "Wymagana jest wyraźna zgoda na wskazany wniosek o zmianę zakresu.");
    if (queue.Recent().Any(job => job.Status == "running" && job.Project.Equals(name, StringComparison.OrdinalIgnoreCase)))
        return Error(409, "Panel wykonuje operację dla tego projektu.");
    return await ScopeResult(() => scope.ApproveAsync(name, taskId, requestId, ct));
});

api.MapPost("/projects/import", async (HttpRequest request, FactoryStore store, CommandQueue queue, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    return await ImportEndpoint.HandleAsync(request, store, queue, ct);
}).RequireRateLimiting("code-import");
api.MapPost("/projects", async (HttpRequest request, FactoryStore store, CommandQueue queue, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    CreateRequest? body;
    try { body = await request.ReadFromJsonAsync<CreateRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane JSON."); }
    if (body?.Name is not { } name || !ValidId(name) || string.IsNullOrWhiteSpace(body.Goal)
        || body.Goal.Length > 8000 || body.Goal.Contains("UZUPELNIJ_CEL", StringComparison.Ordinal))
        return Error(400, "Podaj poprawny identyfikator (1–64 znaki: litery ASCII, cyfry, - lub _) i cel projektu do 8000 znaków.");
    if (body.StartAfterCreate && !body.ConfirmExecution)
        return Error(400, "Wymagana jest zgoda na wykonanie kodu i użycie modeli.");
    var path = FactoryStore.SafePath(store.Root, $"projects/{name}");
    if (Path.Exists(path)) return Error(409, "Projekt o tej nazwie już istnieje.");
    return Accepted(queue.Submit(name, body.StartAfterCreate ? "createAndStart" : "create", body.Goal.Trim()));
});
api.MapPost("/projects/{name}/usage-limit/resume", async (string name, HttpRequest request, FactoryStore store, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    UsageLimitResumeRequest? body;
    try { body = await request.ReadFromJsonAsync<UsageLimitResumeRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane JSON."); }
    if (AgentActivity.UsageWaitId(body?.WaitId) is not { } waitId)
        return Error(400, "Brak poprawnego identyfikatora oczekiwania na limit.");
    try
    {
        using var guard = store.HoldProjectPath(name);
        if (!File.Exists(FactoryStore.SafePath(store.ProjectPath(name), ".factory/state.json")))
            return Error(404, "Nie znaleziono projektu.");
        // Signal the existing invocation only. A stale page must never start another sprint.
        if (!UsageLimitWait.TryResume(store, name, waitId))
            return Error(409, "To oczekiwanie na limit jest już nieaktualne. Odśwież stan projektu.");
        return Results.Json(new { accepted = true }, statusCode: StatusCodes.Status202Accepted);
    }
    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
    { return Error(409, "Nie udało się przekazać agentowi prośby o wznowienie. Odśwież stan projektu."); }
});
api.MapPost("/projects/{name}/actions", async (string name, HttpRequest request, FactoryStore store, CommandQueue queue, CancellationToken ct) =>
{
    if (RequireControls() is { } rejected) return rejected;
    if (!ValidId(name)) return Error(400, "Nieprawidłowa nazwa projektu.");
    ActionRequest? body;
    try { body = await request.ReadFromJsonAsync<ActionRequest>(ct); }
    catch (System.Text.Json.JsonException) { return Error(400, "Niepoprawne dane JSON."); }
    if (body?.Action is not ("start" or "retry" or "runtime-repair" or "launch" or "stop" or "stage-launch" or "stage-stop" or "production-launch" or "production-stop" or "quality" or "glossary")) return Error(400, "Nieznana operacja.");
    if (body.Action is "production-launch" or "production-stop" && PanelAuth.Current(request.HttpContext)?.Account.IsAdmin != true)
        return Error(403, "Tylko administrator może zarządzać środowiskiem Prod.");
    if (body.Action is not ("stop" or "stage-stop" or "production-stop") && !body.ConfirmExecution) return Error(400, "Wymagana jest zgoda na wykonanie kodu.");
    if (!File.Exists(FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/state.json"))) return Error(404, "Nie znaleziono projektu.");
    if (body.ReleaseId is not null || body.Action == "production-launch")
    {
        if (body.Action is not ("stage-launch" or "production-launch") || !Guid.TryParseExact(body.ReleaseId, "N", out _))
            return Error(400, "Wybierz prawidłowe wydanie aplikacji.");
        try
        {
            var release = StageReleaseSnapshots.Read(store, name, body.ReleaseId!);
            if (!Directory.Exists(release.SourcePath)) return Error(404, "Brak plików wydania.");
            _ = StageReleaseSnapshots.ReadPlan(store, name, release.Id);
            return Accepted(queue.Submit(name, body.Action, releaseId: release.Id));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return Error(404, "Nie znaleziono wybranej wersji w tym projekcie."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        { return Error(409, "Nie można potwierdzić planu uruchomienia wersji."); }
    }
    if (body.Action == "runtime-repair")
    {
        try
        {
            var job = queue.Submit(name, body.Action);
            return job is null ? Error(409, "Brak zgłoszenia do wznowienia, sesja Dev jest zajęta lub kolejka jest pełna.") : Accepted(job);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return Error(409, "Nie udało się potwierdzić sesji Dev i stanu zgłoszenia."); }
    }
    return Accepted(queue.Submit(name, body.Action));
});
// A typo in an API route must not return an HTML success page.
api.MapFallback(() => Error(404, "Nie znaleziono endpointu."));
app.Run();

IResult? RequireControls() => cli is null ? Error(403, "Sterowanie projektami jest wyłączone na serwerze.") : null;
static bool ValidId(string name)
{
    try { return FactoryStore.ValidateId(name) == name && !name.Any(c => c is '\n' or '\r'); }
    catch (ArgumentException) { return false; }
}
static IResult Error(int status, string title) => Results.Problem(statusCode: status, title: title);
static CodeQualityOptions ReadQualitySettings(FactoryStore store) =>
    Json.Parse<FactoryOptions>(File.ReadAllText(FactoryStore.SafePath(store.Root, "factory.json"))).CodeQuality
        ?? throw new InvalidDataException("Missing codeQuality settings.");
static object SnykSettings(FactoryStore store, CodeQualityOptions options) => new
{
    options.Enabled, mode = options.SnykMode, credential = new SnykCredentialStore(store).GetStatus()
};
static bool IsSettingsError(Exception e) => e is InvalidDataException or IOException or UnauthorizedAccessException
    or CryptographicException or System.Text.Json.JsonException;
static IResult GlossaryFile(FactoryStore store, string name)
{
    if (!ValidId(name)) return Error(400, "Nieprawidłowy identyfikator projektu.");
    try
    {
        _ = store.Load(name);
        var root = store.ProjectPath(name);
        if (DomainGlossary.Read(root) is null) return Error(404, "Brak słownika domenowego projektu.");
        var path = FactoryStore.SafePath(root, DomainGlossary.ReportPath);
        return File.Exists(path) ? Results.File(path, "text/plain; charset=utf-8") : Error(404, "Brak pliku słownika domenowego.");
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    { return Error(409, "Nie można bezpiecznie odczytać słownika domenowego."); }
}
static IResult FitnessFile(FactoryStore store, string name, bool policy)
{
    if (!ValidId(name)) return Error(400, "Nieprawidłowy identyfikator projektu.");
    try
    {
        var state = store.Load(name);
        var root = store.ProjectPath(name);
        if (!(policy && state.Plan?.Fitness != null) && FitnessEngine.Read(root, state) == null)
            return Error(404, "Brak raportu architektury.");
        var path = FactoryStore.SafePath(root, policy ? FitnessPolicy.ReportPath : FitnessEngine.ReportPath);
        return File.Exists(path) ? Results.File(path, "text/plain; charset=utf-8") : Error(404, "Brak pliku raportu.");
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    { return Error(409, "Nie można bezpiecznie odczytać raportu architektury."); }
}
static IResult QualityReportFile(FactoryStore store, string name, string? taskId)
{
    if (!ValidId(name) || (taskId is not null && !ValidId(taskId))) return Error(400, "Nieprawidłowy identyfikator projektu lub zadania.");
    try
    {
        var state = store.Load(name);
        var reference = taskId is null ? state.CodeQuality : state.Plan?.Tasks.SingleOrDefault(t => t.Id == taskId)?.Execution.CodeQuality;
        if (reference is null) return Error(404, "Brak raportu jakości.");
        // Use the fixed host-owned filename, never a path supplied by the client or snapshot.
        var report = FactoryStore.SafePath(store.ProjectPath(name), taskId is null ? CodeQualityEngine.ReportPath : $"docs/tasks/{taskId}.quality.md");
        return File.Exists(report) ? Results.File(report, "text/plain; charset=utf-8") : Error(404, "Brak pliku raportu jakości.");
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Nie znaleziono projektu."); }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    { return Error(409, "Nie można bezpiecznie odczytać raportu jakości."); }
}
static IResult Accepted(Job? job) => job is null
    ? Error(409, "Projekt ma już operację w panelu lub osiągnięto limit dwóch równoczesnych operacji.")
    : Results.Json(job, statusCode: StatusCodes.Status202Accepted);
static async Task<IResult> ScopeResult(Func<Task<ScopePreview>> operation)
{
    try { return Results.Ok(await operation()); }
    catch (ScopeApprovalException e) { return Error(e.Status, e.Message); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "Brak projektu lub pliku wymaganego do weryfikacji wniosku."); }
    catch (Exception e) when (e is InvalidDataException or ArgumentException or System.Text.Json.JsonException)
    { return Error(409, "Panel nie może potwierdzić poprawności planu lub checkpointu. Nie rozszerzono zakresu."); }
}
static IResult CleanupResponse<T>(string name, CommandQueue queue, Func<T> execute)
{
    if (queue.Recent().Any(job => job.Status == "running" && job.Project.Equals(name, StringComparison.OrdinalIgnoreCase)))
        return Error(409, "Panel wykonuje operację dla tego projektu.");
    try { return Results.Ok(execute()); }
    catch (CleanupConflict e) { return Error(409, e.Message); }
    catch (FileNotFoundException) { return Error(404, "Nie znaleziono projektu lub pliku próby."); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
    { return Error(409, "Nie można bezpiecznie sprawdzić zapisanych prób. Odśwież podgląd lub sprawdź stan i uprawnienia projektu."); }
}
internal sealed record SnykSettingsRequest(string? Token, bool Remove);
internal sealed record CleanupRequest(string? PreviewId, bool ConfirmDelete);
internal sealed record ScopeRequest(string? RequestId, bool ConfirmScope);
internal sealed record CreateRequest(string? Name, string? Goal, bool StartAfterCreate, bool ConfirmExecution);
internal sealed record ActionRequest(string? Action, bool ConfirmExecution, string? ReleaseId = null);
internal sealed record UsageLimitResumeRequest(string? WaitId);
internal sealed record ProjectNeedRequest(string? Description);
internal sealed record FeedbackRequest(string? Kind, string? Title, string? Description, ScreenshotRequest? Screenshot, bool ConfirmImageSharing);
internal sealed record TicketCommentRequest(string? Text);
internal sealed record ProjectDisplayNameRequest(string? DisplayName);
internal sealed record DesignAnswerRequest(string? RequestId, string? Answer);
internal sealed record ScreenshotRequest(string? MimeType, string? Data);
