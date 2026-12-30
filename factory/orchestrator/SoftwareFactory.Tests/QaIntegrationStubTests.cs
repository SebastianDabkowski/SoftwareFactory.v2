using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaIntegrationStubTests
{
    [Fact]
    public void IsolatedLaunchKeepsSystemPathsButDropsHostSettings()
    {
        var info = new ProcessStartInfo();
        info.Environment.Clear();
        info.Environment["PATH"] = "tools";
        foreach (var key in new[] { "ConnectionStrings__Other", "DATABASE_URL", "Payments__Key", "SMTP_PASSWORD", "NODE_OPTIONS", "HOME" })
            info.Environment[key] = "host-secret";
        QaIntegrationStubs.IsolateEnvironment(info, "disposable");
        Assert.Equal("tools", info.Environment["PATH"]);
        Assert.Equal("disposable", info.Environment["HOME"]);
        Assert.DoesNotContain("host-secret", info.Environment.Values);
    }

    [Fact]
    public async Task OptInRequiresDisposableDatabaseAndBothScriptsBeforeStarting()
    {
        using var f = new Fixture();
        var (candidate, plan) = Candidate(f);
        plan.Postgres = null;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => StartAsync(f, candidate, plan));
        Assert.Contains("disposable PostgreSQL", error.Message);
        plan.Postgres = new("ConnectionStrings__Test");
        File.Delete(FactoryStore.SafePath(candidate, "tests/browser/support/stubs/smtpStub.ts"));
        error = await Assert.ThrowsAsync<InvalidDataException>(() => StartAsync(f, candidate, plan));
        Assert.Contains("smtpStub.ts", error.Message);
        Assert.Empty(f.Commands.Calls);
        // Even when a script is present, ordinary previews must not run it.
        plan.Postgres = null;
        await using var normal = await QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None);
        Assert.Empty(normal.IntegrationInstructions);
    }

    [Fact]
    public async Task SupervisedStubsStayPrivateAndReleaseTheirPortsAndDatabase()
    {
        using var f = new Fixture();
        var (candidate, plan) = Candidate(f);
        var route = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), ".factory/qa-runtime.json");
        int[] ports;
        await using (var preview = await StartAsync(f, candidate, plan))
        {
            var instructions = preview.IntegrationInstructions;
            Assert.Contains("ConnectionStrings__Test at 127.0.0.1:51345", instructions);
            Assert.Contains("read-only", instructions);
            Assert.Contains("NOT proof", instructions);
            Assert.DoesNotContain("Password=", instructions);
            int Port(string name) => int.Parse(Regex.Match(instructions, name + @"=(?:http://127\.0\.0\.1:)?(\d+)").Groups[1].Value);
            ports = [Port("INFAKT_STUB_ORIGIN"), Port("SMTP_STUB_CONTROL_ORIGIN"), Port("SMTP_STUB_PORT")];
            Assert.Equal(3, ports.Distinct().Count());
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(route));
            Assert.Equal(2, json.RootElement.GetProperty("services").GetArrayLength());
            Assert.Equal(2, json.RootElement.GetProperty("runtime").GetProperty("processIds").GetArrayLength());
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            foreach (var service in json.RootElement.GetProperty("services").EnumerateArray())
            {
                var response = await http.GetStringAsync(service.GetProperty("healthUrl").GetString());
                Assert.Equal(service.GetProperty("name").GetString() == "backend" ? "temporary-db" : "no-db", response);
            }
            preview.EnsureAlive();
            await http.GetStringAsync($"http://127.0.0.1:{ports[0]}/exit");
            Assert.True(SpinWait.SpinUntil(() => Record.Exception(preview.EnsureAlive) is IOException, TimeSpan.FromSeconds(5)));
            Assert.Contains("qa-invoice", Assert.Throws<IOException>(preview.EnsureAlive).Message);
        }
        Assert.False(File.Exists(route));
        Assert.Equal("rm", f.Commands.Calls.Last().Arguments[0]);
        foreach (var port in ports)
        {
            using var released = new TcpListener(IPAddress.Loopback, port);
            released.Start();
        }
    }

    [Fact]
    public async Task CrashedFixturePreventsPublicationAndCleansUp()
    {
        using var f = new Fixture();
        var (candidate, plan) = Candidate(f);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(candidate, "tests/browser/support/stubs/smtpStub.ts"), "process.exit(2)");
        var error = await Assert.ThrowsAsync<IOException>(() => StartAsync(f, candidate, plan));
        Assert.Contains("qa-mail", error.Message);
        Assert.False(File.Exists(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), ".factory/qa-runtime.json")));
        Assert.Equal("rm", f.Commands.Calls.Last().Arguments[0]);
    }

    private static Task<QaPreviewHost> StartAsync(Fixture f, string candidate, LocalDeployment plan) =>
        QaPreviewHost.StartAsync(f.Store, "proj1", candidate, plan, f.Commands, CancellationToken.None, useIntegrationStubs: true);

    private static (string, LocalDeployment) Candidate(Fixture f)
    {
        f.Commands.OnRun = (command, _) => new CommandResult(0, command.Arguments[0] switch
        {
            "create" => new string('a', 64),
            "port" => "127.0.0.1:51345",
            _ => ""
        });
        var root = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "candidate");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "app.mjs"), """
            import http from 'node:http';
            const db = process.env.ConnectionStrings__Test;
            http.createServer((q,s)=>s.end(db?.includes('Port=51345;') ? 'temporary-db' : 'no-db'))
              .listen(Number(process.argv[3]), '127.0.0.1');
            """);
        const string health = """
            import http from 'node:http';
            if (process.env.ConnectionStrings__Test) process.exit(91);
            const host: string = '127.0.0.1';
            const server = http.createServer((q,s)=>{
                if (q.url === '/exit') { s.end('bye', () => process.exit(9)); return; }
                s.writeHead(q.url === '/__health' ? 200 : 404).end();
            });
            """;
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "tests/browser/support/stubs/inFaktStub.ts"),
            health + "server.listen(Number(process.env.INFAKT_STUB_PORT),host);");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "tests/browser/support/stubs/smtpStub.ts"), health + """
            import net from 'node:net';
            server.listen(Number(process.env.SMTP_STUB_CONTROL_PORT),host);
            net.createServer(s=>s.end('220 test\r\n')).listen(Number(process.env.SMTP_STUB_PORT),host);
            """);
        return (root, new LocalDeployment
        {
            Postgres = new("ConnectionStrings__Test"),
            Services =
            [
                new("backend", new("node", ["app.mjs", "--port", "8101"]), "http://127.0.0.1:8101/", 10),
                new("frontend", new("node", ["app.mjs", "--port", "8102"]), "http://127.0.0.1:8102/", 10)
            ]
        });
    }
}
