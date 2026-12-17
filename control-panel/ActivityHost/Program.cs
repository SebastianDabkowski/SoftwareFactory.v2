using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SoftwareFactory.Core;

// Upgrade bridge for a panel that must keep its CLI children alive. This host
// never starts the panel, command queue, recovery workers or account store.
// Only systemd's group-restricted socket is accepted. Caddy verifies the panel session.
if (Environment.GetEnvironmentVariable("LISTEN_FDS") != "1" ||
    Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString())
    throw new InvalidOperationException("A systemd socket is required.");
var store = new FactoryStore(Environment.GetEnvironmentVariable("FACTORY_ROOT") ?? throw new InvalidOperationException("Missing root."));
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 64 * 1024;
    server.ListenHandle(3);
});
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<AgentEvalDashboard>();
builder.Services.AddRateLimiter(options =>
{
    ProjectCodeArchive.ConfigureLimits(options);
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});
var app = builder.Build();
app.UseRateLimiter();
var api = app.MapGroup("/api");
ProjectCodeArchive.Map(api);
AgentEvalDashboard.Map(api);
// The proxy sets this marker only after the main panel confirms an admin session.
var skills = api.MapGroup("/admin/agent-skills");
skills.AddEndpointFilter((context, next) => context.HttpContext.Request.Headers["X-Factory-Verified-Admin"] == "1"
    ? next(context) : ValueTask.FromResult<object?>(Results.StatusCode(403)));
AgentSkillEndpoints.Map(skills);
var gate = new SemaphoreSlim(1);
ActivitySnapshot? cached = null;
app.MapGet("/api/agent-activity", async (HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    await gate.WaitAsync(ct);
    try
    {
        if (cached == null || DateTimeOffset.UtcNow - cached.SampledAt >= TimeSpan.FromSeconds(4))
            cached = await AgentActivity.ReadAsync(store, ct);
        return Results.Ok(cached);
    }
    finally { gate.Release(); }
});
await app.RunAsync();
