using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaRunnerAccountTests
{
    private static readonly Uri Dev = new("https://factory.example.test/app/proj1/dev/");
    private static QaRunnerAccount Create() =>
        new(Environment.CurrentDirectory, new("App__BootstrapEmail", "App__BootstrapPassword"), false);
    private static AgentRequest Request(QaRunnerAccount account) =>
        new(AgentRole.Qa, "task", Environment.CurrentDirectory, "instructions", account.Instructions)
        { Purpose = "qa", PreviewAccount = account };

    private sealed class Login(QaRunnerAccount account, string session = "one",
        HttpStatusCode status = HttpStatusCode.OK, bool wrongIdentity = false) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal(new Uri(Dev, "api/admin/auth/login"), message.RequestUri);
            var input = await message.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(account.Login, input.GetProperty("email").GetString());
            Assert.Equal(account.Password, input.GetProperty("password").GetString());
            var response = new HttpResponseMessage(status)
                { Content = JsonContent.Create(new { email = wrongIdentity ? "different" : account.Login }) };
            response.Headers.Add("X-Factory-QA-Session", session);
            return response;
        }
    }

    [Fact]
    public async Task IsolatedLoginAndPlaywrightShareOnlyOneScopedPair()
    {
        var account = Create();
        var second = Create();
        Assert.NotEqual(account.Login, second.Login);
        Assert.NotEqual(account.Password, second.Password);
        var handler = new Login(account);
        await account.AuthorizeAsync("task", "SHOP", Dev, "one", _ => Task.FromResult(true), default, handler);
        Assert.Equal(1, handler.Calls);
        var request = Request(account);
        var env = new Dictionary<string, string?> { ["OTHER_PREVIEW_EMAIL"] = "stale" };
        QaRunnerAccount.Apply(request, env, false);
        Assert.Equal(account.Login, env["SHOP_PREVIEW_EMAIL"]);
        Assert.Equal(account.Password, env["SHOP_PREVIEW_PASSWORD"]);
        Assert.Equal(account.Login, env["FACTORY_QA_LOGIN"]);
        Assert.Equal(account.Password, env["FACTORY_QA_PASSWORD"]);
        Assert.DoesNotContain("OTHER_PREVIEW_EMAIL", env.Keys);
        Assert.DoesNotContain(account.Password, Json.Serialize(request));
        Assert.DoesNotContain(account.Login, request.Prompt);
        Assert.Equal("[REDACTED] [REDACTED]", account.Redact(account.Login + " " + account.Password));
        foreach (var other in new[] { request with { Purpose = "consultation" },
            request with { Role = AgentRole.Developer }, request with { Role = AgentRole.Reviewer },
            request with { PreviewAccount = null } })
        {
            var inherited = new Dictionary<string, string?>(env);
            QaRunnerAccount.Apply(other, inherited, false);
            Assert.Empty(inherited);
        }
        QaRunnerAccount.Apply(request, env, true);
        Assert.Empty(env);
        Assert.Throws<IOException>(() => QaRunnerAccount.Apply(request with { TaskId = "other" }, env, false));
        Assert.Throws<IOException>(() => QaRunnerAccount.Apply(request with { WorkingDirectory = "other" }, env, false));
        account.Close();
        Assert.Throws<IOException>(() => QaRunnerAccount.Apply(request, env, false));
        Assert.Empty(env);
    }

    [Fact]
    public async Task RejectsMissingProofAndWrongSessionOrIdentityBeforeGivingCredentialsToQa()
    {
        var account = Create();
        var handler = new Login(account);
        await Assert.ThrowsAsync<IOException>(() => account.AuthorizeAsync("task", "SHOP", Dev, "one",
            _ => Task.FromResult(false), default, handler));
        Assert.Equal(0, handler.Calls);
        foreach (var rejected in new[] { new Login(account, "two"), new Login(account, wrongIdentity: true),
            new Login(account, status: HttpStatusCode.Redirect), new Login(account, status: HttpStatusCode.Unauthorized) })
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => account.AuthorizeAsync("task", "SHOP", Dev,
                "one", _ => Task.FromResult(true), default, rejected));
            Assert.StartsWith(QaRunnerAccount.Error, failure.Message);
            Assert.DoesNotContain(account.Password, failure.Message);
            Assert.DoesNotContain(account.Login, failure.Message);
            Assert.Throws<IOException>(() => QaRunnerAccount.Apply(Request(account), new Dictionary<string, string?>(), false));
        }
    }

    [Fact]
    public void RecheckAllowsAnUpdatedHostReportButNotChangesToTheTestOrApplication()
    {
        using var f = new Fixture();
        var saved = Path.Combine(f.Store.Root, "saved");
        var restored = Path.Combine(f.Store.Root, "restored");
        foreach (var path in new[] { saved, restored })
        {
            FactoryStore.AtomicWrite(Path.Combine(path, FitnessEngine.ReportPath), path);
            FactoryStore.AtomicWrite(Path.Combine(path, "tests/browser/sample.spec.ts"), "original");
        }
        Assert.True(QaRunnerAccount.SameInputs(saved, restored, default));
        FactoryStore.AtomicWrite(Path.Combine(restored, "tests/browser/sample.spec.ts"), "changed");
        Assert.False(QaRunnerAccount.SameInputs(saved, restored, default));
        FactoryStore.AtomicWrite(Path.Combine(restored, "tests/browser/sample.spec.ts"), "original");
        FactoryStore.AtomicWrite(Path.Combine(restored, "src/app.cs"), "previously absent");
        Assert.False(QaRunnerAccount.SameInputs(saved, restored, default));
    }

    [Fact]
    public void ReadsOnlyHostApprovedAliasForThisProject()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Store.Root, "qa-runner-profiles.json");
        Assert.Null(QaRunnerAccount.Profile(f.Store, "proj1"));
        FactoryStore.AtomicWrite(path, """{"proj1":"SHOP","bad":"other key"}""");
        Assert.Equal("SHOP", QaRunnerAccount.Profile(f.Store, "proj1"));
        Assert.Null(QaRunnerAccount.Profile(f.Store, "proj2"));
        Assert.Throws<IOException>(() => QaRunnerAccount.Profile(f.Store, "bad"));
    }
}
