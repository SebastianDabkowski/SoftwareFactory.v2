using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ApplicationReleaseTests
{
    [Fact]
    public void ProbePreservesTheDeclaredBindingUnlessAnActiveReleaseOwnsIt()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var stage = DeploymentValidator.StagePlan(FakeAgents.TestDeployment());
        stage.Services = [new("ui", new("node", ["server.mjs", "18100"]), "http://127.0.0.1:18100/")];
        Assert.Same(stage, ReleaseServicePlan.ForProbe(f.Store, "proj1", stage, root));
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var live = new ApplicationRuntime { Status = RuntimeStatus.Running, Urls = [stage.Services.Single().HealthUrl],
            SupervisorProcessId = self.Id, SupervisorStartedAt = self.StartTime.ToUniversalTime() };
        new StageRuntimeStateStore(f.Store).Save("proj1", new("proj1", live, stage.Services));
        var probe = ReleaseServicePlan.ForProbe(f.Store, "proj1", stage, root);
        Assert.NotEqual(18100, new Uri(probe.Services.Single().HealthUrl).Port);
        Assert.Equal("18100", stage.Services.Single().Command.Arguments[1]);
    }

    [Fact]
    public async Task AcceptedFinalSprintArchivesExactlyOneReleaseWithoutStartingOrReplacingEnvironments()
    {
        using var f = new Fixture();
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var release = Assert.Single(StageReleaseSnapshots.List(f.Store, state));
        Assert.Equal(state.Sprints[^1].Id, release.SprintId);
        Assert.Equal(state.ApplicationVersion.Version, release.Version);
        Assert.Equal(release.Id, StageReleaseSnapshots.Create(f.Store, state).Id);
        Assert.Null(new StageRuntimeStateStore(f.Store).Read("proj1"));
        Assert.Null(new StageRuntimeStateStore(f.Store, FactoryEnvironment.Production).Read("proj1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IntermediateIncrementNeedsSuccessfulCleanLaunchAndDoesNotBlockNextSprint(bool pass)
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        f.Agents.OnRun = request =>
        {
            if (request.Purpose == "increment-release-planning")
            {
                Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions);
                return Task.FromResult(new AgentResult { Summary = "Clean snapshot service", Deployment = FakeAgents.TestDeployment() });
            }
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Developer)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/server.mjs"), "// verified");
            return Task.FromResult(result);
        };
        bool observed = false;
        f.Commands.OnRun = (command, root) =>
        {
            if (!ServiceLaunchProbeTests.IsServiceProbe(command)) return new(0, "pass");
            Assert.NotEqual(f.Store.ProjectPath("proj1"), root);
            Assert.True(File.Exists(Path.Combine(root, "src/task-101/server.mjs")));
            observed = true;
            return pass ? new(0, "ready") : new(1, "failed");
        };
        var state = await new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1, MaxTasksPerSprint = 1 },
            f.Agents, f.Commands).StartAsync("proj1", true);
        var sprint = Assert.Single(state.Sprints);
        Assert.Equal(SprintStatus.Completed, sprint.Status);
        Assert.True(observed);
        Assert.Equal(pass, sprint.ReleaseError is null);
        var releases = StageReleaseSnapshots.List(f.Store, state);
        if (pass)
        {
            var id = Assert.Single(releases).Id;
            Assert.True(StageReleaseSnapshots.ReadPlan(f.Store, "proj1", id).IncrementOnly);
            Assert.Null(state.Deployment.Plan);
        }
        else Assert.Empty(releases);
    }

    [Fact]
    public void TestTotalsIncludeEarlierCommandsFromACompleteRunAndExcludeRetriesAndOtherSprints()
    {
        var now = DateTimeOffset.UtcNow;
        var test = new CommandSpec("dotnet", ["test", "never-public"]);
        var sprint = new SprintRecord { Id = "sprint-0001", Status = SprintStatus.Completed, Goal = "Export",
            Checks = [
                new(test, 1, "private", ".", now.AddMinutes(-2)) { Cases = new(0, 40, 0), TestRunId = "old", TestRunComplete = true },
                new(test, 0, "private", ".", now.AddMinutes(-1)) { Cases = new(40, 0, 1), TestRunId = "new", TestRunComplete = false },
                new(new("node", ["test"]), 0, "private", ".", now) { Cases = new(17, 0, 0), TestRunId = "new", TestRunComplete = true }
            ] };
        var release = ApplicationRelease.Describe("build", "0.1.1", now, sprint);
        Assert.Equal("final", release.TestScope);
        Assert.Equal(57, release.Tests.Sum(s => s.Passed));
        Assert.Equal(0, release.Tests.Sum(s => s.Failed));
        Assert.Equal(1, release.Tests.Sum(s => s.NotRun));
        Assert.DoesNotContain("private", Json.Serialize(release));
        Assert.DoesNotContain("never-public", Json.Serialize(release));
        Assert.Empty(ApplicationRelease.Describe("archive", "0.1.1", now, null).Tests);
    }

    [Fact]
    public void LegacyDigestIncludesTestDataOnlyForVerificationNeverForLaunch()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/a.txt"), "accepted");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "tests/browser/.e2e-data/test.db"), "synthetic");
        var old = new StageReleaseSnapshot("legacy", root, SprintReports.SourceFingerprint(root, false, true), "0.1.1");
        var verified = StageReleaseSnapshots.VerifySource(old);
        Assert.NotEqual(old.Fingerprint, verified.Fingerprint);
        Assert.Equal(SprintReports.SourceFingerprint(root), verified.Fingerprint);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/a.txt"), "altered");
        Assert.Throws<InvalidDataException>(() => StageReleaseSnapshots.VerifySource(old));
    }

    [Fact]
    public async Task BothTargetsRunUnderTheSprintLockWithSeparateFilesAndPorts()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/server.mjs"), """
            import http from 'node:http'; import fs from 'node:fs';
            fs.writeFileSync('dist.txt','generated');
            http.createServer((q,s)=>s.end(process.env.FACTORY_DATA_DIR+'|'+process.env.VITE_BASE_PATH+'|'+process.argv[5]))
              .listen(Number(process.argv[3]), '127.0.0.1');
            """);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "vite.config.ts"), "process.env.VITE_BASE_PATH");
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        state.Plan.Tasks.ForEach(t => t.Status = WorkStatus.Done);
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        var plan = state.Deployment.Plan = FakeAgents.TestDeployment();
        plan.StageServices = [new("frontend", new("node", ["src/server.mjs", "--port", "18100", "--path-base", "/app/proj1/stage/"]),
            "http://127.0.0.1:18100/app/proj1/stage/", 10) { BrowserEntryPoint = true }];
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root);
        state.ApplicationVersion.Version = "0.1.1";
        f.Store.Save(state);
        var release = StageReleaseSnapshots.Create(f.Store, state);
        state.Status = ProjectStatus.Running;
        state.Deployment.Plan = null;
        f.Store.Save(state);
        using var sprint = f.Store.LockProject("proj1");
        var original = File.ReadAllText(f.Store.StatePath("proj1"));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/server.mjs"), "throw Error('dev');");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var runs = new List<Task>();
        try
        {
            foreach (var target in new[] { FactoryEnvironment.Stage, FactoryEnvironment.Production })
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var run = new StageApplicationHost(f.Store, _ => ready.TrySetResult()).RunAsync("proj1", release,
                    StageReleaseSnapshots.ReadPlan(f.Store, "proj1", release.Id), cts.Token, target: target);
                runs.Add(run);
                if (await Task.WhenAny(ready.Task, run).WaitAsync(cts.Token) == run) await run;
            }
            var stage = new StageRuntimeStateStore(f.Store).Read("proj1")!.Runtime;
            var prod = new StageRuntimeStateStore(f.Store, FactoryEnvironment.Production).Read("proj1")!.Runtime;
            Assert.NotEqual(new Uri(stage.Urls.Single()).Port, new Uri(prod.Urls.Single()).Port);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            Assert.Contains("stage-data|/app/proj1/stage/|", await http.GetStringAsync(stage.Urls.Single()));
            Assert.Contains("production-data|/app/proj1/|", await http.GetStringAsync(prod.Urls.Single()));
            Assert.Equal(original, File.ReadAllText(f.Store.StatePath("proj1")));
            Assert.False(File.Exists(Path.Combine(release.SourcePath, "dist.txt")));
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(runs); } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void ViteProductionPlanRebindsPublicOriginAndDoesNotLoadStageEnvironment()
    {
        var plan = FakeAgents.TestDeployment();
        plan.Services = [
            new("backend", new("dotnet", ["run", "--", "--environment", "Development", "--urls", "http://127.0.0.1:19000",
                "--App:PublicBaseUrl", "http://127.0.0.1:19001/app/proj1/stage/"]), "http://127.0.0.1:19000/api/health"),
            new("frontend", new("node", ["--env-file=../../scripts/stage.env", ViteLaunch.Entry, "--port", "19001", "--base", "/app/proj1/stage/"]),
                "http://127.0.0.1:19001/app/proj1/stage/") { BrowserEntryPoint = true }
        ];
        var prod = ReleaseServicePlan.Bind(plan, "proj1", FactoryEnvironment.Production, "https://factory.example.test");
        Assert.Contains("Production", prod.Services[0].Command.Arguments);
        Assert.Contains("https://factory.example.test/app/proj1/", prod.Services[0].Command.Arguments);
        Assert.DoesNotContain("stage.env", Json.Serialize(prod.Services));
        Assert.Contains("/app/proj1/", prod.Services[1].Command.Arguments);
        Assert.Contains("stage.env", Json.Serialize(plan.Services));
        Assert.Contains("build", ProductionFrontend.Build(".", "/app/proj1/").Arguments);
    }
}
