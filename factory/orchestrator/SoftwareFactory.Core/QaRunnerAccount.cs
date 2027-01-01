using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

// Host-owned profile: only the environment prefix is configurable. The candidate cannot
// choose a URL, override arbitrary environment keys, or opt out of the isolation proof.
internal sealed class QaRunnerAccount
{
    internal const string Error = "QA preview account preflight failed: ";
    private readonly string workspace;
    private readonly string password = "Qa!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(18)) + "x4";
    private string? alias;
    private string? task;
    private bool closed;
    internal string Login { get; }
    internal string Password => password;
    internal QaRunnerAccount(string root, LocalProbeBootstrap bootstrap, bool emailRequired)
    {
        workspace = Path.GetFullPath(root);
        var id = "factory-qa-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        Login = bootstrap.TestIdentifier(id, emailRequired);
    }

    internal static string? Profile(FactoryStore store, string project)
    {
        var file = FactoryStore.SafePath(store.Root, "qa-runner-profiles.json");
        if (!File.Exists(file)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            if (!json.RootElement.TryGetProperty(project, out var value)) return null;
            if (value.GetString() is { } prefix && Regex.IsMatch(prefix, @"\A[A-Z][A-Z0-9_]{0,30}\z")
                && prefix != "FACTORY") return prefix;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        throw new IOException(Error + "invalid host QA runner profile.");
    }

    internal string Instructions =>
        "Use the disposable account already supplied to the QA process via FACTORY_QA_LOGIN and FACTORY_QA_PASSWORD. "
        + (alias is null ? "" : $"The host verified admin login and populated {alias}_PREVIEW_EMAIL and {alias}_PREVIEW_PASSWORD for the hosted test. ")
        + "Inherit the environment in Playwright. Do not copy, display or log values, record traces of login or include credentials in commands, reports or artifacts. ";

    internal async Task AuthorizeAsync(string taskId, string? prefix, Uri dev, string session,
        Func<CancellationToken, Task<bool>> verifyBinding, CancellationToken ct, HttpMessageHandler? testHandler = null)
    {
        if (closed || task is not null) throw new IOException(Error + "session unavailable.");
        if (prefix is not null)
        {
            if (!Login.EndsWith("@example.test", StringComparison.Ordinal))
                throw new IOException(Error + "email bootstrap required.");
            try
            {
                if (!await verifyBinding(ct)) throw new IOException(Error + "disposable Dev binding not verified.");
                using var client = new HttpClient(testHandler ?? new HttpClientHandler
                    { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
                    { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 16384 };
                using var response = await client.PostAsJsonAsync(new Uri(dev, "api/admin/auth/login"),
                    new { email = Login, password }, ct);
                if (response.StatusCode != HttpStatusCode.OK || !response.Headers.TryGetValues("X-Factory-QA-Session", out var ids)
                    || !ids.SequenceEqual([session]) || response.Content.Headers.ContentType?.MediaType != "application/json")
                    throw new IOException(Error + $"unexpected admin login response (HTTP {(int)response.StatusCode}) or session.");
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                if (!json.RootElement.TryGetProperty("email", out var email) ||
                    !string.Equals(email.GetString(), Login, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(Error + "admin identity mismatch.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (IOException ex) when (ex.Message.StartsWith(Error, StringComparison.Ordinal)) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                or IOException or OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException)
            {
                throw new IOException(Error + "could not confirm isolated admin login (" + ex.GetType().Name + ").");
            }
        }
        alias = prefix;
        task = taskId;
    }

    internal static void Apply(AgentRequest request, IDictionary<string, string?> env, bool readOnly)
    {
        // Discard inherited values even on non-QA and read-only calls.
        foreach (var key in env.Keys.Where(k => k.Equals("FACTORY_QA_LOGIN", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("FACTORY_QA_PASSWORD", StringComparison.OrdinalIgnoreCase) ||
            k.EndsWith("_PREVIEW_EMAIL", StringComparison.OrdinalIgnoreCase) ||
            k.EndsWith("_PREVIEW_PASSWORD", StringComparison.OrdinalIgnoreCase)).ToArray()) env.Remove(key);
        if (readOnly || request is not { Role: AgentRole.Qa, Purpose: "qa", PreviewAccount: { } account }) return;
        if (account.closed || account.task != request.TaskId || account.workspace != Path.GetFullPath(request.WorkingDirectory))
            throw new IOException(Error + "stale or mismatched QA scope.");
        env["FACTORY_QA_LOGIN"] = account.Login;
        env["FACTORY_QA_PASSWORD"] = account.password;
        if (account.alias is { } prefix)
        {
            env[prefix + "_PREVIEW_EMAIL"] = account.Login;
            env[prefix + "_PREVIEW_PASSWORD"] = account.password;
        }
    }

    internal string Redact(string value) => value.Replace(password, "[REDACTED]", StringComparison.Ordinal)
        .Replace(Login, "[REDACTED]", StringComparison.OrdinalIgnoreCase)
        .Replace(Uri.EscapeDataString(password), "[REDACTED]", StringComparison.Ordinal)
        .Replace(Uri.EscapeDataString(Login), "[REDACTED]", StringComparison.OrdinalIgnoreCase);
    internal void Close() => closed = true;

    // The host refreshes this generated document on sprint closure. The Architect
    // still approves a full new checkpoint including the current report.
    internal static bool SameInputs(string saved, string restored, CancellationToken ct)
    {
        static bool Input(string path) => path != FitnessEngine.ReportPath && SourcePolicy.CanVersion(path);
        return GitWorkspace.SameFiles(WorkspaceManager.Hashes(saved, Input, ct), WorkspaceManager.Hashes(restored, Input, ct));
    }
}
