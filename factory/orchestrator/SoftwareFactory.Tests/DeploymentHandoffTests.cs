using System.Diagnostics;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DeploymentHandoffTests
{
    private static FactoryOrchestrator Factory(Fixture f, int sprints = 1) => new(f.Store,
        new FactoryOptions { MaxSprints = sprints }, f.Agents, f.Commands);

    [Fact]
    public async Task DirectProbeGetsIsolatedBootstrapWithoutLeakingThePassword()
    {
        using var f = new Fixture();
        var passwords = new List<string>();
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer)
                result.Deployment!.ProbeBootstrap = new("Crm__BootstrapAdminLogin", "Crm__BootstrapAdminPassword", "Crm__DataDirectory");
            return Task.FromResult(result);
        };
        f.Commands.OnRunWithEnvironment = (command, env) =>
        {
            if (!ServiceLaunchProbeTests.IsServiceProbe(command)) return new(0, "pass");
            Assert.NotNull(env);
            Assert.Equal("factory-probe-admin", env["Crm__BootstrapAdminLogin"]);
            Assert.Equal(env["FACTORY_DATA_DIR"], env["Crm__DataDirectory"]);
            Assert.True(Directory.Exists(env["FACTORY_DATA_DIR"]));
            passwords.Add(env["Crm__BootstrapAdminPassword"]);
            return new(0, "probe output " + passwords[^1]);
        };
        var result = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, passwords.Count);
        Assert.NotEqual(passwords[0], passwords[1]);
        var journal = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("[REDACTED]", journal);
        Assert.All(passwords, password => Assert.DoesNotContain(password, journal));
    }

    [Fact]
    public void ProbeBootstrapRejectsProcessWideEnvironmentVariables()
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new("PATH", "Crm__Password");
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
    }

    [Fact]
    public void ProbeBootstrapAcceptsFactoryDataDirectoryOnlyAsDataDirectory()
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new("Crm__BootstrapAdminLogin", "Crm__BootstrapAdminPassword", "FACTORY_DATA_DIR");
        DeploymentValidator.Validate(plan);
        plan.ProbeBootstrap = new("FACTORY_DATA_DIR", "Crm__BootstrapAdminPassword");
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
        plan.ProbeBootstrap = new("Crm__BootstrapAdminLogin", "Crm__BootstrapAdminPassword", "PATH");
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
    }

    [Fact]
    public async Task RepeatedDirectProbeExceptionStopsAutomaticRetriesAndRetainsOneBug()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (command, _) => ServiceLaunchProbeTests.IsServiceProbe(command)
            ? new(1, "FACTORY_DIRECT_SERVICES_PROBE\nUnhandled exception. Crm.BootstrapException: Missing bootstrap credentials\n")
            : new(0, "pass");
        var result = await Factory(f, sprints: 5).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(2, result.Deployment.Attempts);
        Assert.Contains("Powtarzający się błąd", result.Error);
        Assert.Equal(2, Assert.Single(result.Bugs).Occurrences);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == "deployment-recovery");
    }

    [Fact]
    public async Task ExplicitHandoffRunsHostWrapperProbesBeforeReviewerAndAgainAfterIntegration()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (command, _) => new(0, command.Arguments.Contains(DeploymentValidator.LaunchHarnessFile)
            ? "HOST_WRAPPER_HTTP_AND_CLEANUP_EVIDENCE" : ServiceLaunchProbeTests.IsServiceProbe(command)
                ? "HOST_DIRECT_SERVICE_HTTP_EVIDENCE" : "ordinary build/test evidence");
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer) result.Status = "needsVerification";
            if (request.Role == AgentRole.Reviewer && request.TaskId == "deployment")
            {
                Assert.Contains("HOST_WRAPPER_HTTP_AND_CLEANUP_EVIDENCE", request.Prompt);
                Assert.Contains("launchEvidence", request.Prompt);
                Assert.Contains("serviceEvidence", request.Prompt);
                Assert.Contains("HOST_DIRECT_SERVICE_HTTP_EVIDENCE", request.Prompt);
                Assert.Single(f.Commands.Calls, ServiceLaunchProbeTests.IsServiceProbe);
                Assert.Single(f.Commands.Calls, c => c.Arguments.Contains(DeploymentValidator.LaunchHarnessFile));
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var probes = f.Commands.Calls.Where(c => c.Arguments.Contains(DeploymentValidator.LaunchHarnessFile)).ToArray();
        Assert.Equal(2, probes.Length);
        Assert.All(probes, c => Assert.True(c.RequireCleanExit));
        Assert.Equal(2, f.Commands.Calls.Count(ServiceLaunchProbeTests.IsServiceProbe));
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("deployment.handoff", log);
        Assert.Contains("deployment.launch_verification.finished", log);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 37)]
    public async Task LaunchReviewUsesCurrentStructuredStdoutDespiteNoisyLogs(bool validResult, int exitCode)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer)
            {
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, DeploymentValidator.LaunchHarnessFile), $$"""
                    process.stdout.write('a'.repeat(140_000) + '\r\n');
                    process.stdout.write('LAUNCH_RESULT {malformed}\r\n');
                    if ({{(validResult ? "true" : "false")}}) process.stdout.write('LAUNCH_RESULT {"scenario":"current stdout","naturalOuterDrain":true}\r\n');
                    process.stderr.write('LAUNCH_RESULT {"scenario":"stderr is not evidence"}\n' + 's'.repeat(9000));
                    process.exitCode = {{exitCode}};
                    """);
            }
            return Task.FromResult(result);
        };
        var factory = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 1 }, f.Agents, new RealLaunchProbeCommands(f.Commands));
        var state = await factory.StartAsync("proj1", true);
        var reviews = f.Agents.Calls.Where(r => r.Role == AgentRole.Reviewer && r.TaskId == "deployment").ToArray();
        if (exitCode != 0)
        {
            Assert.Equal(ProjectStatus.Blocked, state.Status);
            Assert.Empty(reviews);
            Assert.Contains("Verification failed (37)", state.Deployment.Error);
            return;
        }
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var prompt = Assert.Single(reviews).Prompt;
        var input = Json.Parse<JsonElement>(prompt[(prompt.IndexOf("\n{", StringComparison.Ordinal) + 1)..]);
        var evidence = Assert.Single(input.GetProperty("launchEvidence").EnumerateArray());
        Assert.Equal(new string('s', 6000), evidence.GetProperty("output").GetString());
        Assert.Equal(validResult, evidence.TryGetProperty("launchResult", out var structured));
        if (validResult)
        {
            Assert.Equal("current stdout", structured.GetProperty("scenario").GetString());
            Assert.True(structured.GetProperty("naturalOuterDrain").GetBoolean());
        }
    }

    private sealed class RealLaunchProbeCommands(ICommandRunner fallback) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, string root, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? environment = null) =>
            (command.Arguments.Contains(DeploymentValidator.LaunchHarnessFile) ? new ProcessCommandRunner() : fallback)
            .RunAsync(command, root, cancellationToken, environment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedCandidateIsNeverApprovedButExplicitRetryRestoresPreparedScripts(bool legacyMissingCheckpoint)
    {
        using var f = new Fixture();
        bool blocked = true;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Architect && request.TaskId == "deployment-recovery")
            {
                Assert.Contains("Deployer blocked", request.Prompt);
                return Task.FromResult(new AgentResult { Summary = "Use isolated startup configuration and verify readiness." });
            }
            if (request.Role == AgentRole.Deployer && !blocked)
            {
                Assert.Equal("retained candidate", File.ReadAllText(FactoryStore.SafePath(request.WorkingDirectory, "scripts/retain-marker.txt")));
                Assert.Contains("Use isolated startup configuration and verify readiness.", request.Prompt);
            }
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer && blocked)
            {
                FactoryStore.AtomicWrite(FactoryStore.SafePath(request.WorkingDirectory, "scripts/retain-marker.txt"), "retained candidate");
                result.Status = "blocked";
                result.Messages = [new(AgentRole.Architect, "Waiting for host evidence")];
            }
            return Task.FromResult(result);
        };
        var factory = Factory(f);
        await Assert.ThrowsAsync<AgentBlockedException>(() => factory.StartAsync("proj1", true));
        var failed = f.Store.Load("proj1");
        Assert.Equal(WorkStatus.Failed, failed.Deployment.Status);
        Assert.Equal(FailureKind.Infrastructure, failed.Deployment.FailureKind);
        Assert.NotNull(failed.Deployment.ReworkWorkspace);
        Assert.False(Directory.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts")));
        Assert.DoesNotContain(f.Commands.Calls, c => c.Arguments.Contains(DeploymentValidator.LaunchHarnessFile));
        var calls = f.Agents.Calls.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.StartAsync("proj1", true));
        Assert.Equal(calls, f.Agents.Calls.Count); // unknown/genuine blocker is NOT auto-retried
        if (legacyMissingCheckpoint)
        {
            failed = f.Store.Load("proj1");
            failed.Deployment.ReworkWorkspace = null; // old factory saved blocked without its checkpoint
            f.Store.Save(failed);
        }
        blocked = false;
        var recovered = await factory.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, recovered.Status);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == "deployment-recovery");
        Assert.Contains("deployment.architect.decision", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
        Assert.Equal("retained candidate", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "scripts/retain-marker.txt")));
    }

    [Fact]
    public async Task BlockedCandidateWithUnownedChangesIsNotEligibleForRework()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer)
            {
                File.WriteAllText(FactoryStore.SafePath(request.WorkingDirectory, "src/task-101/code.txt"), "unowned edit");
                result.Status = "blocked";
            }
            return Task.FromResult(result);
        };
        await Assert.ThrowsAsync<AgentBlockedException>(() => Factory(f).StartAsync("proj1", true));
        Assert.Null(f.Store.Load("proj1").Deployment.ReworkWorkspace);
        Assert.Equal("implementation task-101", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/task-101/code.txt")));
        Assert.Contains("deployment.checkpoint.rejected", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task MissingWrapperProbeCreatesActionableBugWithoutReviewOrPublishing()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer) result.Deployment!.LaunchVerification = [];
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
        Assert.Contains("launchVerification", state.Bugs[0].Description);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "deployment");
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts/start.ps1")));
    }

    [Fact]
    public async Task FailingWrapperProbeCannotCloseExistingDeploymentBug()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        await factory.PlanAsync("proj1");
        await factory.RunAsync("proj1", true);
        var state = f.Store.Load("proj1");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await new BugTracker(f.Store, journal).ReportAsync(state,
            new WorkItem { Id = "deployment", Title = "Launch cleanup" }, AgentRole.Reviewer, "Establish actual wrapper cleanup.");
        f.Commands.OnRun = (command, _) => new(command.Arguments.Contains(DeploymentValidator.LaunchHarnessFile) ? 1 : 0, "wrapper left a service alive");
        var failed = await factory.StartAsync("proj1", true);
        Assert.All(failed.Bugs, bug => Assert.Equal(BugStatus.Open, bug.Status));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "deployment");
        Assert.Equal(WorkStatus.Failed, failed.Deployment.Status);
    }

    [Theory]
    [InlineData(AgentRole.Developer, "task-101", false)]
    [InlineData(AgentRole.Reviewer, "deployment", false)]
    [InlineData(AgentRole.Deployer, "task-101", false)]
    [InlineData(AgentRole.Deployer, "deployment", true)]
    public async Task HandoffDoesNotBypassOtherRoleProtocolsOrPendingMessages(AgentRole role, string task, bool messages)
    {
        using var f = new Fixture();
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult
        {
            Status = "needsVerification", Summary = "candidate", Deployment = FakeAgents.TestDeployment(),
            Messages = messages ? [new(AgentRole.Architect, "pending")] : []
        });
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal)
            .ExecuteAsync(role, task, f.Store.ProjectPath("proj1"), "test", default));
    }

    [Fact]
    public async Task RealFiniteProbeCannotPassByLeavingAChildAndInheritedPipesBehind()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        var script = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "scripts/leaky.mjs");
        FactoryStore.AtomicWrite(script, """
            import {spawn} from 'node:child_process';
            import {writeFileSync} from 'node:fs';
            // Windows libuv normally cleans non-detached children on parent exit; bypass
            // that library behavior to test the FACTORY job's own orphan detection.
            const child=spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:'inherit',detached:process.platform==='win32'});
            writeFileSync('child.pid',String(child.pid));
            setTimeout(()=>process.exit(0),250);
            """);
        using var unrelated = new Process { StartInfo = ProcessTools.StartInfo("node", ["-e", "setInterval(()=>{},1000)"], f.Store.ProjectPath("proj1")) };
        unrelated.Start();
        try
        {
            var result = await new ProcessCommandRunner().RunAsync(new("node", ["scripts/leaky.mjs"], TimeoutSeconds: 15, RequireCleanExit: true), f.Store.ProjectPath("proj1"), default);
            Assert.Equal(125, result.ExitCode);
            Assert.Contains("NOT proof of graceful", result.Output);
            var child = int.Parse(File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "child.pid")));
            Assert.False(IsAlive(child));
            Assert.False(unrelated.HasExited); // never kill an unrelated process by name or port
        }
        finally { await ProcessTools.StopAsync(unrelated); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutOrCancellationCleansActualVerificationTree(bool cancel)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "scripts/wait.mjs"), """
            import {spawn} from 'node:child_process';
            import {writeFileSync} from 'node:fs';
            const child=spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:'inherit'});
            writeFileSync('child.pid',String(child.pid));
            setInterval(()=>{},1000);
            """);
        using var cts = new CancellationTokenSource();
        if (cancel) cts.CancelAfter(TimeSpan.FromSeconds(2));
        var command = new CommandSpec("node", ["scripts/wait.mjs"], TimeoutSeconds: cancel ? 20 : 2, RequireCleanExit: true);
        var run = new ProcessCommandRunner().RunAsync(command, f.Store.ProjectPath("proj1"), cts.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else await Assert.ThrowsAsync<TimeoutException>(() => run);
        var child = int.Parse(File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "child.pid")));
        Assert.False(IsAlive(child));
    }

    private static bool IsAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}
