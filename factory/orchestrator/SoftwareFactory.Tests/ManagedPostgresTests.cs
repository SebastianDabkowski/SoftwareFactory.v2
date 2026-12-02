using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ManagedPostgresTests
{
    private const string ConnectionKey = "ConnectionStrings__Marketplace";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectProbesUseIsolatedChildEnvironmentAndRemoveOwnedContainer(bool failProbe)
    {
        using var f = new Fixture();
        PrepareWithPostgres(f);
        var ids = new List<string>();
        var removed = new List<string>();
        var secrets = new List<string>();
        var dataPaths = new List<string>();
        var probes = 0;
        f.Commands.OnRunWithEnvironment = (command, environment) =>
        {
            if (command.FileName == "docker")
            {
                switch (command.Arguments[0])
                {
                    case "image": return new(0, "cached");
                    case "create":
                        Assert.Contains("127.0.0.1::5432", command.Arguments);
                        Assert.Contains("postgres:17-alpine", command.Arguments);
                        Assert.Contains("--rm", command.Arguments);
                        Assert.DoesNotContain("--mount", command.Arguments);
                        var secret = environment!["POSTGRES_PASSWORD"];
                        Assert.DoesNotContain(command.Arguments, argument => argument.Contains(secret));
                        secrets.Add(secret);
                        var id = new string(ids.Count == 0 ? 'a' : 'b', 64);
                        ids.Add(id);
                        return new(0, id + "\r\n");
                    case "port": return new(0, "127.0.0.1:32768\n");
                    case "rm": removed.Add(command.Arguments[^1]); break;
                }
                return new(0, "ok");
            }
            if (ServiceLaunchProbeTests.IsServiceProbe(command))
            {
                probes++;
                Assert.StartsWith("Host=127.0.0.1;Port=32768;", environment![ConnectionKey]);
                Assert.EndsWith("Password=" + secrets[^1], environment[ConnectionKey]);
                dataPaths.Add(environment["FACTORY_DATA_DIR"]);
                Assert.True(Directory.Exists(dataPaths[^1]));
                Assert.DoesNotContain(f.Store.ProjectPath("proj1"), dataPaths[^1]);
                File.WriteAllText(Path.Combine(dataPaths[^1], "probe-marker"), "isolated");
                return new(failProbe ? 1 : 0, "probe output for " + environment[ConnectionKey]);
            }
            Assert.Null(environment); // wrapper verification remains independent
            return new(0, "ok");
        };
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, f.Commands);
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(failProbe ? ProjectStatus.Blocked : ProjectStatus.Completed, state.Status);
        Assert.Equal(failProbe ? 1 : 2, probes);
        Assert.Equal(ids, removed);
        Assert.Equal(dataPaths.Count, dataPaths.Distinct().Count());
        Assert.All(dataPaths, path => Assert.False(Directory.Exists(path)));
        Assert.Equal(secrets.Count, secrets.Distinct().Count());
        var history = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("[REDACTED]", history);
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, history));
        Assert.Equal(!failProbe, f.Agents.Calls.Any(r => r.TaskId == "deployment" && r.Role == AgentRole.Reviewer));
    }

    [Fact]
    public async Task InvalidPortMappingCleansUpAndNeverProbesServices()
    {
        using var f = new Fixture();
        PrepareWithPostgres(f);
        var id = new string('c', 64);
        f.Commands.OnRun = (command, _) => command.Arguments.FirstOrDefault() switch
        {
            "create" => new(0, id), "port" => new(0, "0.0.0.0:5432"), _ => new(0, "ok")
        };
        var ex = await Assert.ThrowsAsync<IOException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.Contains("loopback port", ex.Message);
        Assert.DoesNotContain(f.Commands.Calls, ServiceLaunchProbeTests.IsServiceProbe);
        Assert.Contains(f.Commands.Calls, c => c.FileName == "docker" && c.Arguments.SequenceEqual(new[] { "rm", "--force", "--volumes", id }));
    }

    [Theory]
    [InlineData("NODE_OPTIONS", 17)]
    [InlineData("ConnectionStrings__", 17)]
    [InlineData("ConnectionStrings__Marketplace=secret", 17)]
    [InlineData(ConnectionKey, 99)]
    public void ManagedPostgresOnlyAcceptsConnectionKeyAndKnownMajor(string key, int version)
    {
        var plan = FakeAgents.TestDeployment();
        plan.Postgres = new(key, version);
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
    }

    private static void PrepareWithPostgres(Fixture f) => f.Agents.OnRun = r =>
    {
        var result = f.Agents.Default(r);
        if (r.Role == AgentRole.Deployer)
        {
            Assert.Contains("deployment.postgres", r.Prompt);
            result.Deployment!.Postgres = new(ConnectionKey);
            result.Status = "needsVerification";
        }
        return Task.FromResult(result);
    };
}
