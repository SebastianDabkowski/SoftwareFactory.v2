using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DeploymentRegressionTests
{
    private const string Spec = "tests/e2e/specs/post-contract.spec.ts";
    private const string Repair = "repair-0001";
    private const string ProjectFile = "tests/backend/Sample.Tests/Sample.Tests.csproj";
    private const string MissingFramework = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";
    private const string FrameworkBlock = $"Reproduced bug-0001 on a clean copy. dotnet test {ProjectFile} failed with NETSDK1013.";
    private const string FrameworkError = $"sdk.targets(109,5): error NETSDK1013: The TargetFramework value '' was not recognized. [/tmp/clean source/{ProjectFile}]";
    private const string Marker = "scripts/retained.txt";
    private const string BrowserFailure = """
          x  2 specs\post-contract.spec.ts:42:1 › post authorization and discovery
          1) specs\post-contract.spec.ts:42:1 › post authorization and discovery
            Test timeout of 90000ms exceeded.
            Error: End of central directory record signature not found. Either not a zip file, or file is truncated.
          1 failed
        """;

    [Fact]
    public async Task StructuredSourceBlockContinuesThroughSourceAndDeploymentGatesWithoutReplayingAcceptedWork()
    {
        using var f = new Fixture();
        SetUpPlan(f);
        var deployments = 0;
        f.Agents.OnRun = request =>
        {
            var response = AgentWithSpec(request, f);
            if (request.Role == AgentRole.Deployer)
            {
                switch (++deployments)
                {
                    case 2:
                        Assert.Contains("bug-0001", request.Prompt);
                        Write(request.WorkingDirectory, Marker, "retained scripts candidate");
                        response.Status = "blocked";
                        response.SourceRegression = new("bug-0001", Spec);
                        response.Summary = "The second browser scenario stays on /search/users after pressing Enter on Hashtag.";
                        break;
                    case 3:
                        Assert.Equal("retained scripts candidate", File.ReadAllText(FactoryStore.SafePath(request.WorkingDirectory, Marker)));
                        Assert.Equal("verified correction", File.ReadAllText(FactoryStore.SafePath(request.WorkingDirectory, Spec)));
                        Assert.Equal(BugStatus.InProgress, Assert.Single(f.Store.Load("proj1").Bugs).Status);
                        break;
                }
            }
            if (request is { Role: AgentRole.Reviewer, TaskId: "deployment" })
            {
                Assert.Equal(3, deployments);
                Assert.Equal(BugStatus.InProgress, Assert.Single(f.Store.Load("proj1").Bugs).Status);
            }
            return Task.FromResult(response);
        };
        f.Commands.OnRun = (command, _) => IsWrapper(command) && deployments == 1 ? new(1, BrowserFailure) : new(0, "pass");

        var result = await Factory(f, sprints: 3).StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(WorkStatus.Done, result.Deployment.Status);
        Assert.Equal(new[] { SprintStatus.NeedsRework, SprintStatus.NeedsRework, SprintStatus.Completed }, result.Sprints.Select(s => s.Status));
        Assert.Single(f.Agents.Calls, a => a is { Role: AgentRole.Developer, TaskId: "task-101" });
        Assert.Single(f.Agents.Calls, a => a is { Role: AgentRole.Qa, TaskId: Repair });
        Assert.Single(f.Agents.Calls, a => a is { Role: AgentRole.Reviewer, TaskId: Repair });
        Assert.Equal(3, f.Commands.Calls.Count(IsWrapper));
        Assert.Equal(4, f.Commands.Calls.Count(ServiceLaunchProbeTests.IsServiceProbe));
        Assert.Equal(2, f.Commands.Calls.Count(c => c.Arguments.Contains(DeploymentValidator.LaunchHarnessFile)));
        var bug = Assert.Single(result.Bugs);
        Assert.Equal(Repair, bug.SourceRepairTaskId);
        Assert.Equal("deployment", bug.TaskId);
        Assert.Equal(BugStatus.Resolved, bug.Status);
        Assert.Contains("deployment.regression.routed", File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl")));
    }

    [Fact]
    public async Task ExistingDeployerBlockRoutesOnNormalStartAndFailedSourceGateCannotCloseTicket()
    {
        using var f = new Fixture();
        var before = await SeedLegacyBlock(f);
        f.Agents.OnRun = request => Task.FromResult(AgentWithSpec(request, f));
        f.Commands.OnRun = (command, root) => root.Contains(Repair, StringComparison.Ordinal) && command.WorkingDirectory == "tests/e2e"
            ? new(1, "Navigation is still broken") : new(0, "pass");

        var result = await Factory(f).StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Blocked, result.Status);
        Assert.Equal(WorkStatus.Pending, result.Deployment.Status);
        Assert.Equal(before.Deployment.Attempts, result.Deployment.Attempts);
        Assert.Equal(before.Deployment.ReworkWorkspace, result.Deployment.ReworkWorkspace);
        var task = Assert.Single(result.Plan!.Tasks, t => t.IsRepair);
        Assert.Equal(Repair, task.Id);
        Assert.Equal(WorkStatus.Failed, task.Status);
        // The shared browser suite is granted by the host. The repair itself only owns the original source and failed spec.
        Assert.Equal(new[] { "src/task-101", Spec, "tests/browser" }, task.OwnedPaths);
        Assert.Contains("tests/browser", task.PreGrantedPaths);
        var evaluations = File.ReadLines(Path.Combine(f.Store.HistoryPath("proj1"), AgentEvalHistory.FileName))
            .Select(Json.Parse<AgentEvalSample>).Where(sample => sample.TaskId == Repair);
        var delivery = Assert.Single(evaluations, sample => sample.Purpose == "implementation-verification");
        Assert.Equal("Developer", delivery.Role);
        Assert.Equal("fail", delivery.Outcome);
        Assert.Contains("hosta", Assert.Single(delivery.Checks).Label);
        Assert.Equal(new[] { "task-101" }, task.DependsOn);
        Assert.Contains("sprint-0001", result.Bugs[0].SprintIds);
        Assert.Equal(before.Bugs[0].Description, result.Bugs[0].Description);
        Assert.Equal(Repair, result.Bugs[0].SourceRepairTaskId);
        Assert.Equal(BugStatus.Open, result.Bugs[0].Status);
        Assert.DoesNotContain(f.Agents.Calls, c => c.Role == AgentRole.Deployer || c is { Role: AgentRole.Developer, TaskId: "task-101" });
        Assert.Equal("original test", File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), Spec)));
    }

    [Theory]
    [InlineData("wrong-ticket")]
    [InlineData("different-spec")]
    [InlineData("infrastructure")]
    [InlineData("missing-checkpoint")]
    public async Task LegacyRecoveryWithoutCorroborationStillRequiresExplicitRetry(string reason)
    {
        using var f = new Fixture();
        var state = await SeedLegacyBlock(f);
        switch (reason)
        {
            case "wrong-ticket": state.Deployment.Error = state.Deployment.Error!.Replace("Bug-0001", "Bug-0002"); break;
            case "different-spec": state.Bugs[0].Description = state.Bugs[0].Description.Replace("post-contract", "different"); break;
            case "infrastructure": state.Bugs[0].Description = state.Bugs[0].Description.Replace("Test timeout of 90000ms exceeded.", "Error: Executable doesn't exist."); break;
            case "missing-checkpoint": state.Deployment.ReworkWorkspace = "missing-attempt"; break;
        }
        f.Store.Save(state);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Factory(f).StartAsync("proj1", true));
        Assert.Contains("--retry-failed", error.Message);
        Assert.Empty(f.Agents.Calls);
        Assert.Empty(f.Commands.Calls);
        Assert.Null(Assert.Single(f.Store.Load("proj1").Bugs).SourceRepairTaskId);
    }

    [Fact]
    public async Task CleanBuildFailureContinuesThroughDeveloperQaAndDeploymentWithoutAnOperatorRetry()
    {
        using var f = new Fixture();
        f.Plan.Tasks[0].OwnedPaths.Add(ProjectFile);
        f.Plan.Verification.Add(new("dotnet", ["test", ProjectFile]));
        var deployments = 0;
        const string correction = "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
        f.Agents.OnRun = request =>
        {
            if (request is { Role: AgentRole.Developer, TaskId: Repair })
            {
                Assert.Contains("NETSDK1013", request.Prompt);
                Write(request.WorkingDirectory, ProjectFile, correction);
                return Task.FromResult(new AgentResult { Summary = "Restore test project target" });
            }
            if (request is { Role: AgentRole.Developer, TaskId: "task-101" })
                Write(request.WorkingDirectory, ProjectFile, MissingFramework);
            var response = f.Agents.Default(request);
            if (request.Role == AgentRole.Deployer && ++deployments == 2)
            {
                response.Status = "blocked";
                response.Summary = FrameworkBlock;
                response.SourceRegression = new("bug-0001", ProjectFile);
            }
            return Task.FromResult(response);
        };
        f.Commands.OnRun = (command, _) => DeploymentValidator.IsLaunchHarness(command) && deployments == 1
            ? new(1, FrameworkError) : new(0, "pass");

        var state = await Factory(f, sprints: 3).StartAsync("proj1", true);

        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(3, deployments);
        Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Qa, TaskId: Repair });
        Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Reviewer, TaskId: Repair });
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
        Assert.Equal(correction, File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), ProjectFile)));
    }

    [Fact]
    public async Task EmptyFrameworkInCleanCopyRoutesOnlyTheTestProjectOnce()
    {
        using var f = new Fixture();
        var state = await SeedFrameworkBlock(f);
        var checkpoint = state.Deployment.ReworkWorkspace;
        var route = DeploymentRegressionRecovery.TryRoute(f.Store, state);

        Assert.NotNull(route);
        Assert.Contains("NETSDK1013", route.Summary);
        Assert.Equal(WorkStatus.Pending, state.Deployment.Status);
        Assert.Equal(checkpoint, state.Deployment.ReworkWorkspace);
        var repair = Assert.Single(state.Plan!.Tasks, t => t.IsRepair);
        Assert.Equal(ProjectFile, Assert.Single(repair.OwnedPaths));
        Assert.Contains("bin/obj", repair.Description);
        Assert.Contains(repair.Verification, c => c.Arguments is ["test", ProjectFile]);
        var bug = Assert.Single(state.Bugs);
        Assert.Equal(BugStatus.Open, bug.Status);
        Assert.Equal(repair.Id, bug.SourceRepairTaskId);
        state.Deployment.Status = WorkStatus.Failed;
        Assert.Null(DeploymentRegressionRecovery.TryRoute(f.Store, state));
        Assert.Single(state.Plan.Tasks, t => t.IsRepair);
    }

    [Theory]
    [InlineData("already-fixed")]
    [InlineData("different-project")]
    [InlineData("wrong-error")]
    [InlineData("nonempty-framework")]
    [InlineData("missing-test-command")]
    [InlineData("unowned")]
    [InlineData("not-host")]
    [InlineData("unknown-command")]
    public async Task EmptyFrameworkNeedsMatchingEvidenceAndAnUnfixedProject(string reason)
    {
        using var f = new Fixture();
        var state = await SeedFrameworkBlock(f);
        var notes = state.Bugs[0].Comments;
        var evidence = notes[^1];
        switch (reason)
        {
            case "already-fixed": Write(f.Store.ProjectPath("proj1"), ProjectFile, "<Project><Import Project=\"../../../src/backend/Directory.Build.props\"/></Project>"); break;
            case "different-project": notes[^1] = evidence with { Body = evidence.Body.Replace(ProjectFile, "tests/Other.csproj") }; break;
            case "wrong-error": notes[^1] = evidence with { Body = evidence.Body.Replace("NETSDK1013", "NETSDK1045") }; break;
            case "nonempty-framework": notes[^1] = evidence with { Body = evidence.Body.Replace("value ''", "value 'invalid'") }; break;
            case "missing-test-command": state.Plan!.Verification.RemoveAll(c => c.FileName == "dotnet"); break;
            case "unowned": state.Plan!.Tasks[0].OwnedPaths.Remove(ProjectFile); break;
            case "not-host": notes[^1] = evidence with { Author = AgentRole.Deployer }; break;
            case "unknown-command": notes[^1] = evidence with { Body = evidence.Body.Replace("verify-launch.mjs", "other.mjs") }; break;
        }
        Assert.Null(DeploymentRegressionRecovery.TryRoute(f.Store, state));
        Assert.Null(state.Bugs[0].SourceRepairTaskId);
        Assert.Equal(WorkStatus.Failed, state.Deployment.Status);
    }

    private static async Task<ProjectState> SeedFrameworkBlock(Fixture f)
    {
        var state = await SeedLegacyBlock(f);
        state.Plan!.Tasks[0].OwnedPaths.Add(ProjectFile);
        state.Plan.Verification.Add(new("dotnet", ["test", ProjectFile]));
        Write(f.Store.ProjectPath("proj1"), ProjectFile, MissingFramework);
        state.Deployment.Error = "Deployer blocked: " + FrameworkBlock;
        var command = new CommandSpec("node", [DeploymentValidator.LaunchHarnessFile]);
        var failure = "Verification failed (1): node\nCommand: " + Json.Serialize(command)
            + "\n[verify-launch] clean-copy test diagnostic: " + Json.Serialize(new {
                phase = $"dotnet test {ProjectFile}", exit = 1,
                stdout = FrameworkError
            }).Replace(@"\u0027", "'");
        state.Bugs[0].Comments.Add(new("host-test", DateTimeOffset.UtcNow, null, "changesRequested", failure, 1));
        return state;
    }

    private static async Task<ProjectState> SeedLegacyBlock(Fixture f)
    {
        SetUpPlan(f);
        f.Agents.OnRun = r => Task.FromResult(AgentWithSpec(r, f));
        f.Commands.OnRun = (command, _) => IsWrapper(command) ? new(1, BrowserFailure) : new(0, "pass");
        var state = await Factory(f).StartAsync("proj1", true);
        state.Deployment.Error = $"Deployer blocked: Bug-0001 reproduced on Windows. With tracing temporarily disabled, {Spec}:122 timed out waiting for the Hashtag searchbox. The route remained /search/users, not /search/tags.";
        state.Deployment.FailureKind = FailureKind.Infrastructure;
        f.Store.Save(state);
        f.Agents.Calls.Clear();
        f.Commands.Calls.Clear();
        return state;
    }

    private static AgentResult AgentWithSpec(AgentRequest request, Fixture f)
    {
        if (request is { Role: AgentRole.Developer, TaskId: Repair })
        {
            Assert.Contains("bug-0001", request.Prompt);
            Write(request.WorkingDirectory, Spec, "verified correction");
            return new() { Summary = "Incremental source correction" };
        }
        if (request is { Role: AgentRole.Developer, TaskId: "task-101" }) Write(request.WorkingDirectory, Spec, "original test");
        return f.Agents.Default(request);
    }

    private static void SetUpPlan(Fixture f)
    {
        f.Plan.Tasks[0].OwnedPaths.Add("tests/e2e/specs");
        f.Plan.Verification.Add(new("npm", ["run", "test:e2e"], "tests/e2e"));
    }

    private static FactoryOrchestrator Factory(Fixture f, int sprints = 1) => new(f.Store,
        new FactoryOptions { MaxSprints = sprints, MaxAttempts = 1 }, f.Agents, f.Commands);

    private static bool IsWrapper(CommandSpec c) => c.Arguments.Contains("scripts/test.ps1") || c.Arguments.Contains("scripts/test.sh");
    private static void Write(string root, string path, string content) => FactoryStore.AtomicWrite(FactoryStore.SafePath(root, path), content);
}
