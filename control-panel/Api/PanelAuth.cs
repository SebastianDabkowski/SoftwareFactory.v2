internal static class PanelAuth
{
    private static readonly object IdentityKey = new();
    private static readonly HashSet<string> PublicPaths = new(StringComparer.OrdinalIgnoreCase)
    { "/api/health", "/api/auth/session", "/api/auth/login", "/api/auth/register" };

    public static PanelIdentity? Current(HttpContext context) => context.Items.TryGetValue(IdentityKey, out var identity) ? (PanelIdentity?)identity : null;

    public static async Task Guard(HttpContext context, RequestDelegate next, PanelAccounts accounts)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api")) { await next(context); return; }
        var identity = accounts.Authenticate(request);
        if (identity is null && !PublicPaths.Contains(request.Path.Value?.TrimEnd('/') ?? ""))
        {
            await Problem(401, "Zaloguj się do panelu.").ExecuteAsync(context);
            return;
        }
        // No CORS is enabled. The custom header excludes cross-origin form/simple requests,
        // and a cross-origin script cannot set it without a successful preflight.
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            var importing = HttpMethods.IsPost(request.Method) && request.Path.Equals("/api/projects/import", StringComparison.OrdinalIgnoreCase);
            if (!importing && !request.HasJsonContentType()) { await Problem(415, "Oczekiwano application/json.").ExecuteAsync(context); return; }
            if (request.Headers["X-Factory-Request"] != "1") { await Problem(403, "Żądanie musi pochodzić z panelu.").ExecuteAsync(context); return; }
        }
        context.Items[IdentityKey] = identity;
        await next(context);
    }

    public static void Map(RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth");
        auth.MapGet("/session", (HttpContext context) => Results.Ok(new { account = Current(context)?.Account }));
        auth.MapPost("/login", IResult (HttpContext context, Credentials body, PanelAccounts accounts) =>
        {
            var identity = accounts.Login(body.Username, body.Password);
            if (identity is null) return Problem(401, "Nieprawidłowy login lub hasło albo konto jest nieaktywne.");
            return SignedIn(context, accounts, identity);
        }).RequireRateLimiting("credentials");
        auth.MapPost("/register", IResult (HttpContext context, Credentials body, PanelAccounts accounts) =>
        {
            if (!PanelAccounts.ValidUsername(body.Username) || !PanelAccounts.ValidPassword(body.Password))
                return Problem(400, "Login: 3–32 znaki (litery ASCII, cyfry, - i _). Hasło: 14–256 znaków.");
            var identity = accounts.Register(body.Username!, body.Password!, body.Invite);
            if (identity is null) return Problem(409, "Nie można zarejestrować konta. Sprawdź login i jednorazowy kod.");
            return SignedIn(context, accounts, identity);
        }).RequireRateLimiting("credentials");
        auth.MapPost("/logout", (HttpContext context, PanelAccounts accounts) =>
        {
            accounts.EndSession(context);
            return Results.Ok(new { account = (PanelAccount?)null });
        });
        auth.MapPost("/password", IResult (HttpContext context, PasswordChange body, PanelAccounts accounts) =>
        {
            if (!PanelAccounts.ValidPassword(body.NewPassword)) return Problem(400, "Nowe hasło musi mieć 14–256 znaków.");
            var identity = accounts.ChangePassword(Current(context)!, body.OldPassword, body.NewPassword!);
            if (identity is null) return Problem(400, "Sprawdź obecne hasło i podaj inne nowe hasło.");
            return SignedIn(context, accounts, identity);
        }).RequireRateLimiting("credentials");

        var admin = api.MapGroup("/admin");
        admin.AddEndpointFilter((context, next) => Current(context.HttpContext)?.Account.IsAdmin == true
            ? next(context) : ValueTask.FromResult<object?>(Problem(403, "Wymagane jest konto administratora.")));
        AgentModelSettingsEndpoints.Map(admin.MapGroup("/agent-models"));
        AgentSkillEndpoints.Map(admin.MapGroup("/agent-skills"));
        PublicOriginSettingsEndpoints.Map(admin.MapGroup("/public-origin"));
        ProjectDeletion.Map(admin);
        admin.MapGet("/accounts", (PanelAccounts accounts) => Results.Ok(accounts.AdminView()));
        admin.MapPost("/invite", (PanelAccounts accounts) => Results.Ok(new { code = accounts.RotateInvite() }));
        admin.MapPost("/invite/revoke", (PanelAccounts accounts) => { accounts.RevokeInvite(); return Results.Ok(new { inviteAvailable = false }); });
        admin.MapPost("/accounts/{username}/status", IResult (string username, AccountStatus body, PanelAccounts accounts) =>
            body.Enabled is not { } enabled ? Problem(400, "Podaj status konta.")
            : accounts.SetAccountEnabled(username, enabled) ? Results.Ok(accounts.AdminView())
            : Problem(404, "Nie znaleziono konta operatora."));
    }

    private static IResult SignedIn(HttpContext context, PanelAccounts accounts, PanelIdentity identity)
    {
        accounts.StartSession(context, identity);
        return Results.Ok(new { account = identity.Account });
    }
    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);
    private sealed record Credentials(string? Username, string? Password, string? Invite);
    private sealed record PasswordChange(string? OldPassword, string? NewPassword);
    private sealed record AccountStatus(bool? Enabled);
}
