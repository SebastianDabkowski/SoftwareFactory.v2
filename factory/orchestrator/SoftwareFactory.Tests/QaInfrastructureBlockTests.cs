using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaInfrastructureBlockTests
{
    private static AgentResult Block(string message) => new() { Status = "blocked", Summary = message };

    [Fact]
    public async Task RepeatedMissingRunnerVariablesStopOnSecondBlockAndRestoreQaChangesAfterRepair()
    {
        using var f = new Fixture();
        var host = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxQaRetries = 3 }, f.Agents, f.Commands);
        const string first = "13 tests passed. BILETIO_PREVIEW_EMAIL and BILETIO_PREVIEW_PASSWORD are missing from the test runner. Stage acceptance pending.";
        const string second = "Hosted test stopped before login because BILETIO_PREVIEW_PASSWORD and BILETIO_PREVIEW_EMAIL were still absent from the runner.";
        var calls = 0;
        var checksBeforeRepair = 0;
        f.Agents.OnRun = request =>
        {
            if (request.Role == AgentRole.Qa)
            {
                var test = Path.Combine(request.WorkingDirectory, "src", request.TaskId, "regression.test.ts");
                switch (++calls)
                {
                    case 1:
                        File.WriteAllText(test, "QA regression");
                        return Task.FromResult(Block(first));
                    case 2: return Task.FromResult(Block(second));
                    default:
                        Assert.True(f.Commands.Calls.Count > checksBeforeRepair);
                        Assert.Equal("QA regression", File.ReadAllText(test));
                        Assert.Contains("restored the candidate", request.Prompt);
                        break;
                }
            }
            return Task.FromResult(f.Agents.Default(request));
        };
        await host.PlanAsync("proj1");
        var blocked = await host.RunAsync("proj1", true);
        var task = Assert.Single(blocked.Plan!.Tasks);
        Assert.Equal(2, calls);
        Assert.Equal(ProjectStatus.Blocked, blocked.Status);
        Assert.Equal(FailureKind.Infrastructure, task.FailureKind);
        Assert.Equal("Qa blocked: " + second, task.Error);
        Assert.Equal(2, task.Comments.Count(c => c.Author == AgentRole.Qa && c.Kind == "blocked" && c.Attempt == task.Attempts));
        Assert.Contains("\"qaDevOpsRequested\": true", Json.Serialize(task.Execution));
        Assert.Equal("qa", task.Execution.Checkpoint?.Next);
        Assert.Equal(task.ReworkWorkspace, task.Execution.Checkpoint?.Workspace);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.DevOps or AgentRole.Reviewer);
        checksBeforeRepair = f.Commands.Calls.Count;

        var resumed = await host.RunAsync("proj1", true, retryFailed: true);
        Assert.Equal(ProjectStatus.Completed, resumed.Status);
        Assert.False(Assert.Single(resumed.Plan!.Tasks).Execution.QaDevOpsRequested);
        Assert.Equal(3, calls);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
    }

    [Fact]
    public async Task DifferentBlockersAllowIndependentRetest()
    {
        using var f = new Fixture();
        var host = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxQaRetries = 3 }, f.Agents, f.Commands);
        var calls = 0;
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Qa ? ++calls switch
        {
            1 => Block("VITE_API_URL is absent."),
            2 => Block("VITE_CSV_URL is absent."),
            _ => f.Agents.Default(request)
        } : f.Agents.Default(request));
        await host.PlanAsync("proj1");
        var result = await host.RunAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(3, calls);
        Assert.False(Assert.Single(result.Plan!.Tasks).Execution.QaDevOpsRequested);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Reviewer);
    }

    [Fact]
    public void ProductDefectsAndPolicyDecisionsAreNotRepeatedInfrastructureSignals()
    {
        Assert.Null(QaInfrastructureBlock.Signature(Block("Operator stage acceptance is still pending.")));
        Assert.Null(QaInfrastructureBlock.Signature(Block("Missing validation of payment token.")));
        var defect = Block("The hosted preview accepted an unauthorized payment.");
        defect.Findings = [new("critical", "security", "Unauthorized payment", "Reproduced in a sandbox", 1)];
        Assert.Null(QaInfrastructureBlock.Signature(defect));
    }
}
