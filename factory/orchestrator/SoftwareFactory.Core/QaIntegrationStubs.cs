using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SoftwareFactory.Core;

/// <summary>Private test fixtures for candidates implementing the inFakt/SMTP browser test contract.</summary>
internal sealed class QaIntegrationStubs(int invoice, int smtp, int control, string databaseKey, int databasePort)
{
    private const string InvoiceScript = "tests/browser/support/stubs/inFaktStub.ts";
    private const string MailScript = "tests/browser/support/stubs/smtpStub.ts";
    private static readonly HashSet<string> SystemVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "COMSPEC", "TEMP", "TMP", "TMPDIR", "LANG", "DOTNET_ROOT"
    };

    public LocalService[] Services { get; } =
    [
        new("qa-invoice", new("node", ["--experimental-strip-types", InvoiceScript]), $"http://127.0.0.1:{invoice}/__health"),
        new("qa-mail", new("node", ["--experimental-strip-types", MailScript]), $"http://127.0.0.1:{control}/__health")
    ];

    public string Instructions => $"""
        The host provided a fresh disposable PostgreSQL lease ({databaseKey} at 127.0.0.1:{databasePort}) to the preview backend only.
        For local QA helpers only use INFAKT_STUB_ORIGIN=http://127.0.0.1:{invoice} SMTP_STUB_CONTROL_ORIGIN=http://127.0.0.1:{control} SMTP_STUB_HOST=127.0.0.1 SMTP_STUB_PORT={smtp}.
        These reachable candidate stubs are NOT proof of backend routing or payment isolation.
        First verify with read-only checks that this HTTPS preview session and backend actually use that distinct disposable database.
        Only then may you use tests/browser/support/kaApi.ts api.configureIntegrations() with synthetic credentials on this preview's authenticated test API.
        Before any reservation, order, payment or send, verify by read-only checks the effective inFakt and SMTP destinations match these stubs and all other affected integrations including payments are isolated and non-delivering.
        If any proof is missing, stop before the affected action and report the gap. Never use live credentials, sends or charges.
        """ + " ";

    internal async Task<object> InspectAsync(Uri dev, string session, DockerPostgresLease lease,
        int apiPid, int apiPort, int invoicePid, int mailPid, Action ensureAlive, CancellationToken ct)
    {
        static object Denied(string reason) => new { version = 1, verified = false, reason };
        ensureAlive();
        await QaPublicAddress.VerifyAsync(dev, session, ct);
        await QaPublicAddress.VerifyAsync(new Uri(dev, "api/health"), session, ct, "application/json");
        if (!await lease.IsDisposableAtAsync(databasePort, ct)) return Denied("lease");
        if (!QaPreviewConnections.BoundToLease(apiPid, apiPort, databasePort)) return Denied("database");
        if (!QaPreviewConnections.Listens(invoicePid, invoice) || !QaPreviewConnections.Listens(mailPid, smtp)
            || !QaPreviewConnections.Listens(mailPid, control)) return Denied("stubs");
        ensureAlive();
        return new
        {
            version = 1, verified = true, devUrl = dev.AbsoluteUri, session,
            invoiceOrigin = $"http://127.0.0.1:{invoice}", smtpHost = "127.0.0.1", smtpPort = smtp,
            smtpControlOrigin = $"http://127.0.0.1:{control}"
        };
    }

    // The public router can choose a second API alias instead of the browser entry.
    // Never attest a different process just because both responses carry the same session.
    internal static bool HasSingleApi(IReadOnlyCollection<LocalService> services, LocalService backend)
    {
        var uri = DeploymentValidator.HealthUri(backend.HealthUrl);
        return uri.Scheme == "http" && uri.Host == "127.0.0.1" && !backend.BrowserEntryPoint
            && services.Count(s => s.Name.ToLowerInvariant() is "api" or "backend" or "stage-backend") == 1
            && services.Any(s => s.Name == backend.Name && s.Name.ToLowerInvariant() is ("api" or "backend")
                && !s.BrowserEntryPoint && DeploymentValidator.HealthUri(s.HealthUrl)
                    .GetLeftPart(UriPartial.Authority) == uri.GetLeftPart(UriPartial.Authority));
    }

    internal static bool Supports(string workspace, LocalDeployment plan) =>
        OperatingSystem.IsLinux() && plan.Postgres is not null &&
        plan.Services.Any(s => s.Name.Equals("backend", StringComparison.OrdinalIgnoreCase)
            || s.Name.Equals("api", StringComparison.OrdinalIgnoreCase))
        && File.Exists(FactoryStore.SafePath(workspace, InvoiceScript))
        && File.Exists(FactoryStore.SafePath(workspace, MailScript));

    internal static void Validate(string workspace, LocalDeployment plan, LocalService? backend)
    {
        if (plan.Postgres is null || backend is null)
            throw new InvalidDataException("QA integration stubs require disposable PostgreSQL and a backend or api service.");
        foreach (var script in new[] { InvoiceScript, MailScript })
            if (!File.Exists(FactoryStore.SafePath(workspace, script)))
                throw new InvalidDataException($"QA integration stub missing from candidate: {script}.");
    }

    internal static QaIntegrationStubs Create(IEnumerable<LocalService> services, DockerPostgresLease? postgres)
    {
        if (postgres is null || postgres.Volume is not null)
            throw new InvalidDataException("QA integration stubs require a disposable PostgreSQL lease.");
        var (key, connection) = postgres.Environment.Single();
        var db = new DbConnectionStringBuilder { ConnectionString = connection };
        var dbPort = int.Parse((string)db["Port"], System.Globalization.CultureInfo.InvariantCulture);
        var used = services.Select(s => DeploymentValidator.HealthUri(s.HealthUrl).Port).ToHashSet();
        used.Add(dbPort);
        var held = new List<TcpListener>();
        int NextPort()
        {
            while (true)
            {
                var socket = new TcpListener(IPAddress.Loopback, 0);
                held.Add(socket);
                socket.Start();
                var port = ((IPEndPoint)socket.LocalEndpoint).Port;
                if (used.Add(port)) return port;
            }
        }
        try { return new(NextPort(), NextPort(), NextPort(), key, dbPort); }
        finally { foreach (var socket in held) socket.Stop(); }
    }

    internal static void IsolateEnvironment(ProcessStartInfo info, string directory)
    {
        // Avoid inheriting connection strings, provider credentials, user secrets and Node startup hooks.
        foreach (var key in info.Environment.Keys.Where(k => !SystemVariables.Contains(k)).ToArray())
            info.Environment.Remove(key);
        info.Environment["HOME"] = info.Environment["USERPROFILE"] = info.Environment["DOTNET_CLI_HOME"] = directory;
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    }

    internal void Configure(ProcessStartInfo info)
    {
        info.Environment["INFAKT_STUB_PORT"] = invoice.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["SMTP_STUB_PORT"] = smtp.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["SMTP_STUB_CONTROL_PORT"] = control.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal async Task WaitReadyAsync(HttpClient http, Action ensureAlive, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var target = "";
        try
        {
            while (true)
            {
                ensureAlive();
                try
                {
                    foreach (var service in Services)
                    {
                        target = service.HealthUrl;
                        using var response = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                        response.EnsureSuccessStatusCode();
                    }
                    target = $"SMTP 127.0.0.1:{smtp}";
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, smtp, deadline.Token);
                    // Closing before the banner is received can reset the peer's socket.
                    var stream = socket.GetStream();
                    var banner = new byte[512];
                    var length = 0;
                    while (length < banner.Length && !banner.AsSpan(0, length).Contains((byte)'\n'))
                    {
                        var count = await stream.ReadAsync(banner.AsMemory(length), deadline.Token);
                        if (count == 0) break;
                        length += count;
                    }
                    if (!banner.AsSpan(0, length).StartsWith("220 "u8))
                        throw new IOException($"QA integration stub at {target} did not return an SMTP greeting.");
                    ensureAlive();
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or SocketException || ex is OperationCanceledException && !deadline.IsCancellationRequested) { }
                await Task.Delay(150, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"QA integration stub did not become ready at {target}.");
        }
    }
}
