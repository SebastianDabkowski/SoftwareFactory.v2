using System.Net.Sockets;
using System.Text;

namespace SoftwareFactory.Core;

/// <summary>One read-only, local rendezvous per disposable Dev lease. No endpoint on the public router.</summary>
internal sealed class QaIntegrationBinding : IAsyncDisposable
{
    internal const string Contract = """
        HOST DEV VERIFICATION CONTRACT (Linux). The host supplies FACTORY_QA_BINDING_SOCKET only to the
        assigned repair/QA agent for its private Dev session. Use node:net.createConnection({path: process.env.FACTORY_QA_BINDING_SOCKET}).
        Send nothing. Read UTF-8 through EOF with a 25s timeout, parse one JSON object. Require version === 1,
        verified === true, and devUrl exactly equal to BOTH the canonical WEB_BASE_URL and API_ORIGIN + '/'.
        Require session to equal x-factory-qa-session on current UI and API health GETs (no redirects).
        invoiceOrigin, smtpHost, smtpPort (number), smtpControlOrigin must exactly match the loopback stub targets.
        A successful reply means the host just checked both public routes, the candidate API process's actual
        connection to the disposable PostgreSQL lease and the private stub listeners. Never trust a flag alone.
        If the database pool has idled, use a harmless public read of a nonexistent item on that same Dev API
        before checking. Never use a cached reply from another operation, a different target or another run.
        Reject missing/invalid evidence and mixed local/remote URLs before login or writes in EVERY hosted spec.
        Keep separate local E2E checks local. Use a shared Playwright preflight, not a blanket throw or a skip.
        Only after host proof may an authenticated test helper initialize the verified disposable database
        with synthetic test settings pointing ONLY at the identified stubs. Read back the effective invoice
        and mail settings before any business writes and check payment is local/manual without real charges.
        Assert SMTP receipt via the private stub and invoice capture. Do not send live mail, bill or use real secrets.
        """;

    private readonly DirectoryInfo directory;
    private readonly Socket server;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    internal string SocketPath { get; }

    internal QaIntegrationBinding(Func<CancellationToken, Task<object>> inspect)
    {
        directory = Directory.CreateTempSubdirectory("sf-dev-");
        SocketPath = Path.Combine(directory.FullName, "proof.sock");
        server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Dev binding requires Linux.");
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            server.Bind(new UnixDomainSocketEndPoint(SocketPath));
            server.Listen(8);
            worker = ServeAsync(inspect, stop.Token);
        }
        catch
        {
            server.Dispose();
            directory.Delete(true);
            stop.Dispose();
            throw;
        }
    }

    private async Task ServeAsync(Func<CancellationToken, Task<object>> inspect, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var connection = await server.AcceptAsync(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                object result;
                try { result = await inspect(deadline.Token); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException
                    or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException
                    or TimeoutException or System.ComponentModel.Win32Exception)
                {
                    // Do not leak exception messages, database addresses, credentials or command lines.
                    result = new { version = 1, verified = false, reason = "unavailable" };
                }
                using var stream = new NetworkStream(connection);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(Json.Serialize(result)), deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            { /* One disconnected or timed-out client must not disable later checks. */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await worker; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            server.Dispose();
            stop.Dispose();
            directory.Delete(true);
        }
    }
}
