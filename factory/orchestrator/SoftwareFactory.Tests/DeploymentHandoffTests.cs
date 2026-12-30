using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DeploymentHandoffTests
{
    private static FactoryOrchestrator Factory(Fixture f, int sprints = 1) => new(f.Store,
        new FactoryOptions { MaxSprints = sprints }, f.Agents, f.Commands);

    [Fact]
    public async Task DeploymentSelfFixMatchesExactExhaustedAttemptAndRunsOneSprint()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (command, _) => ServiceLaunchProbeTests.IsServiceProbe(command)
            ? new(1, "todo: HTTP 404 at the UI entry point") : new(0, "pass");
        var blocked = await Factory(f).StartAsync("proj1", true);
        var last = blocked.Sprints[^1];
        var recovery = new DeploymentSelfFix(last.Id, blocked.Deployment.Attempts);
        Assert.Equal(SprintStatus.NeedsRework, last.Status);
        Assert.True(recovery.Matches(blocked));
        Assert.False((recovery with { Attempt = recovery.Attempt + 1 }).Matches(blocked));
        Assert.DoesNotContain(f.Commands.Calls, c => DeploymentValidator.LaunchHarnessFile == c.Arguments.FirstOrDefault());

        var recovered = await Factory(f, sprints: 5).StartAsync("proj1", true, retryFailed: true, deploymentSelfFix: recovery);
        var final = recovered.Sprints[^1];
        Assert.True(final.AutomaticDeploymentRecovery);
        Assert.Equal(last.Number + 1, final.Number);
        Assert.Equal(recovery.Attempt + 1, recovered.Deployment.Attempts);
        Assert.Equal(ProjectStatus.Blocked, recovered.Status);
        Assert.False(new DeploymentSelfFix(final.Id, recovered.Deployment.Attempts).Matches(recovered));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Factory(f).StartAsync("proj1", true, retryFailed: true, deploymentSelfFix: recovery));
        Assert.Equal(final.Id, f.Store.Load("proj1").Sprints[^1].Id);
    }

    [Fact]
    public void DocumentedHandoffPassesStagePlanValidation()
    {
        var instructions = File.ReadAllText(FindDeployerInstructions());
        var examples = Regex.Matches(instructions, @"(?ms)^```json\r?\n(.*?)\r?\n```\r?$");
        Assert.True(examples.Count >= 2, "Expected a response example and a Unix verification command.");
        var example = examples[0].Groups[1].Value;
        var fields = Json.Parse<JsonElement>(example).GetProperty("deployment");
        Assert.Equal(JsonValueKind.Array, fields.GetProperty("stagePreparation").ValueKind);
        var deployment = Assert.IsType<LocalDeployment>(PiAgentRunner.ParseResult(example).Deployment);
        if (!OperatingSystem.IsWindows())
            deployment.Verification = [Json.Parse<CommandSpec>(examples[1].Groups[1].Value)];

        DeploymentValidator.Validate(deployment);
        var stage = DeploymentValidator.StagePlan(deployment);
        Assert.Empty(stage.StagePreparation);
        var backend = new Uri(Assert.Single(stage.Services, s => s.Name == "backend").HealthUrl);
        var frontend = Assert.Single(stage.Services, s => s.Name == "frontend");
        Assert.True(frontend.BrowserEntryPoint);
        Assert.True(Assert.Single(deployment.Services, s => s.Name == "frontend").BrowserEntryPoint);
        Assert.Equal(new Uri(new Uri(frontend.HealthUrl), backend.PathAndQuery).AbsoluteUri, frontend.ProxyHealthUrl);
        Assert.Contains(backend.GetLeftPart(UriPartial.Authority), frontend.Command.Arguments);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("dev-port")]
    public async Task InvalidStageServicesStopDeploymentBeforeVerificationReviewOrIntegration(string variant)
    {
        using var f = new Fixture();
        var commandsAtHandoff = -1;
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role != AgentRole.Deployer || request.TaskId != "deployment") return Task.FromResult(result);

            commandsAtHandoff = f.Commands.Calls.Count;
            result.Status = "needsVerification";
            var response = JsonSerializer.SerializeToNode(result, Json.Options)!.AsObject();
            var deployment = response["deployment"]!.AsObject();
            switch (variant)
            {
                case "missing": deployment.Remove("stageServices"); break;
                case "null": deployment["stageServices"] = null; break;
                case "empty": deployment["stageServices"] = new JsonArray(); break;
                case "dev-port": deployment["stageServices"] = deployment["services"]!.DeepClone(); break;
                default: throw new ArgumentOutOfRangeException(nameof(variant));
            }
            return Task.FromResult(PiAgentRunner.ParseResult(response.ToJsonString()));
        };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Factory(f).StartAsync("proj1", true));
        Assert.Equal(variant == "dev-port"
            ? "Stage services must use different ports from development services."
            : "Stage deployment plan is missing; the Deployer must prepare stageServices.", error.Message);
        Assert.Equal(commandsAtHandoff, f.Commands.Calls.Count);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Reviewer && r.TaskId == "deployment");
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts", "start.ps1")));
        var state = f.Store.Load("proj1");
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(WorkStatus.Failed, state.Deployment.Status);
        Assert.Null(state.Deployment.Plan);
    }

    private static string FindDeployerInstructions()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "factory", "agents", "deployer.md");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("Cannot find the checked-in factory/agents/deployer.md.");
    }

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
        Assert.Equal(4, passwords.Count);
        Assert.Equal(passwords.Count, passwords.Distinct().Count());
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

    [Theory]
    [InlineData("App__BootstrapLogin", "App__BootstrapPassword", null, "username")]
    [InlineData("App__BootstrapEmail", "App__BootstrapPassword", "App__DataDirectory", "email")]
    [InlineData("APP_BOOTSTRAP_EMAIL", "APP_BOOTSTRAP_PASSWORD", "FACTORY_DATA_DIR", "email")]
    [InlineData("APP_BOOTSTRAP_EMAIL", "APP_BOOTSTRAP_PASSWORD", null, null)]
    public void ProbeBootstrapAcceptsDocumentedDeclarationsInDevAndStage(
        string login, string password, string? dataDirectory, string? loginFormat)
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new(login, password, dataDirectory) { LoginFormat = loginFormat };
        DeploymentValidator.Validate(plan);
        Assert.Equal(plan.ProbeBootstrap, DeploymentValidator.StagePlan(plan).ProbeBootstrap);
    }

    [Theory]
    [InlineData(null, "App__Password", null, null)]
    [InlineData("App__Login", null, null, null)]
    [InlineData("", "App__Password", null, null)]
    [InlineData("APP_BOOTSTRAP_LOGIN", "App__Password", null, null)]
    [InlineData("App__Login", "app__login", null, null)]
    [InlineData("App__Login", "App__Password", "APP__PASSWORD", null)]
    [InlineData("PATH", "App__Password", null, null)]
    [InlineData("App__Login", "App__Password", "PATH", null)]
    [InlineData("FACTORY_DATA_DIR", "App__Password", null, null)]
    [InlineData("App__Login", "FACTORY_DATA_DIR", null, null)]
    [InlineData("APP_BOOTSTRAP_EMAIL", "OTHER_BOOTSTRAP_PASSWORD", null, "email")]
    [InlineData("APP_BOOTSTRAP_EMAIL", "APP_BOOTSTRAP_PASSWORD", null, "username")]
    [InlineData("App__Login", "App__Password", null, "phone")]
    public void ProbeBootstrapRejectsInvalidDeclarationsInDevAndStage(
        string? login, string? password, string? dataDirectory, string? loginFormat)
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new(login!, password!, dataDirectory) { LoginFormat = loginFormat };
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.StagePlan(plan));
    }

    [Fact]
    public void ProbeBootstrapAdminEmailPairIsPreviewOnly()
    {
        var plan = FakeAgents.TestDeployment();
        plan.ProbeBootstrap = new("APP_BOOTSTRAP_ADMIN_EMAIL", "APP_BOOTSTRAP_ADMIN_PASSWORD") { LoginFormat = "email" };

        DeploymentValidator.ValidatePreview(plan);
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.Validate(plan));
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.StagePlan(plan));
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
        var recovery = Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect && r.TaskId == "deployment-recovery");
        Assert.Contains("supported only in QA preview, not dev/stage", recovery.Prompt);
        Assert.Contains("revalidation of a saved plan", recovery.Prompt);
        var deployer = f.Agents.Calls.Last(r => r.Role == AgentRole.Deployer && r.TaskId == "deployment");
        Assert.Contains("supported only in QA preview, not dev/stage", deployer.Prompt);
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
                Assert.Contains("stageServiceEvidence", request.Prompt);
                Assert.Equal(2, f.Commands.Calls.Count(ServiceLaunchProbeTests.IsServiceProbe));
                Assert.Single(f.Commands.Calls, c => c.Arguments.Contains(DeploymentValidator.LaunchHarnessFile));
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var probes = f.Commands.Calls.Where(c => c.Arguments.Contains(DeploymentValidator.LaunchHarnessFile)).ToArray();
        Assert.Equal(2, probes.Length);
        Assert.All(probes, c => Assert.True(c.RequireCleanExit));
        Assert.Equal(4, f.Commands.Calls.Count(ServiceLaunchProbeTests.IsServiceProbe));
        var log = File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
        Assert.Contains("deployment.handoff", log);
        Assert.Contains("deployment.launch_verification.finished", log);
    }

    [Theory]
    [InlineData("--TODO_PATH_BASE /", "/", true)]
    [InlineData("--TODO_PATH_BASE=/", "/", true)]
    [InlineData("--TODO_PATH_BASE /app/todo/stage/", "/app/todo/stage/", true)]
    [InlineData("--TODO_PATH_BASE /other/", "/", false)]
    [InlineData("--TODO_WEB_ROOT /", "/", false)]
    [InlineData("--TODO_WEB_ROOT=/opt/workspace/dist", "/", false)]
    [InlineData("--TODO_WEB_ROOT C:/workspace/dist", "/", false)]
    public async Task StageAcceptsMatchingHttpBasePathsAndRejectsAbsoluteFilesystemPaths(string option, string healthPath, bool valid)
    {
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request is { Role: AgentRole.Deployer, TaskId: "deployment" })
            {
                var args = new[] { "bin/Release/net10.0/ToDo.Api.dll", "--TODO_WEB_ROOT", "../frontend/dist" }
                    .Concat(option.Split(' ')).ToArray();
                result.Deployment!.StageServices = [new("todo-stage", new("dotnet", args, "src/backend"),
                    "http://127.0.0.1:5180" + healthPath) { BrowserEntryPoint = true }];
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(valid ? WorkStatus.Done : WorkStatus.Failed, state.Deployment.Status);
        if (valid)
            Assert.Contains(f.Commands.Calls, command => ServiceLaunchProbeTests.IsServiceProbe(command) && command.Arguments[^1].Contains(":5180"));
        else
        {
            Assert.Contains("Stage service 'todo-stage' argument", state.Deployment.Error);
            Assert.Contains("absolute filesystem path", state.Deployment.Error);
            Assert.NotNull(state.Deployment.ReworkWorkspace);
            Assert.DoesNotContain(f.Commands.Calls, ServiceLaunchProbeTests.IsServiceProbe);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagePreparationUsesACleanSnapshotAndStageFailurePreventsReview(bool changeSource)
    {
        using var f = new Fixture();
        string? stageRoot = null;
        var stageProbed = false;
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer)
                result.Deployment!.StagePreparation = [new("node", ["scripts/prepare-stage.mjs"])];
            return Task.FromResult(result);
        };
        f.Commands.OnRun = (command, root) =>
        {
            if (command.Arguments.Contains("scripts/prepare-stage.mjs"))
            {
                stageRoot = root;
                Assert.True(command.RequireCleanExit);
                Assert.DoesNotContain(f.Store.ProjectPath("proj1"), root);
                Assert.True(File.Exists(Path.Combine(root, "scripts", "start.sh")));
                Assert.False(Directory.Exists(Path.Combine(root, "dist")));
                var target = changeSource ? "scripts/start.sh" : "dist/stage-build";
                FactoryStore.AtomicWrite(FactoryStore.SafePath(root, target), "stage preparation");
            }
            if (ServiceLaunchProbeTests.IsServiceProbe(command) && command.Arguments[^1].Contains(":18100/"))
            {
                stageProbed = true;
                Assert.Equal(stageRoot, root);
                Assert.True(File.Exists(Path.Combine(root, "dist", "stage-build")));
                return new(1, "Stage returned HTTP 404");
            }
            return new(0, "pass");
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(!changeSource, stageProbed);
        Assert.Contains(changeSource ? "changed accepted source files" : "[stage]", state.Deployment.Error);
        Assert.NotNull(stageRoot);
        Assert.False(Directory.Exists(stageRoot));
        Assert.DoesNotContain(f.Agents.Calls, request => request is { Role: AgentRole.Reviewer, TaskId: "deployment" });
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts", "start.sh")));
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
    public async Task ExplicitRetryRestoresScriptsAfterProviderOverloadDuringDeploymentConsultation()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        var phase = 0;
        f.Agents.OnRun = request =>
        {
            if (phase == 1 && request.TaskId == "deployment-recovery" && request.Role == AgentRole.Architect)
                throw new InvalidOperationException("Codex error: Our servers are currently overloaded. Please try again later.");
            var result = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer)
            {
                var path = FactoryStore.SafePath(request.WorkingDirectory, "scripts/candidate.txt");
                if (phase == 0)
                {
                    FactoryStore.AtomicWrite(path, "retained");
                    result.Status = "blocked";
                }
                else Assert.Equal("retained", File.ReadAllText(path));
            }
            return Task.FromResult(result);
        };
        await Assert.ThrowsAsync<AgentBlockedException>(() => factory.StartAsync("proj1", true));
        phase = 1;
        var outage = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.StartAsync("proj1", true, retryFailed: true));
        Assert.Contains("overloaded", outage.Message);
        Assert.False(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "scripts/candidate.txt")));
        phase = 2;
        var state = await factory.StartAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal("retained", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "scripts/candidate.txt")));
        Assert.DoesNotContain(f.Agents.Calls, r => r.TaskId == "deployment-recovery" && r.Role == AgentRole.Ba);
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
