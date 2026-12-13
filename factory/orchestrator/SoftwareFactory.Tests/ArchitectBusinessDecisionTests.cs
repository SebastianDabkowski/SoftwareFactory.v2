using System.Text.Json.Nodes;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ArchitectBusinessDecisionTests
{
    private static TeamMessage[] Messages(Fixture f) =>
        File.ReadLines(Path.Combine(f.Store.HistoryPath("proj1"), EventJournal.MessagesFile))
            .Select(line => Json.Parse<TeamMessage>(Json.Parse<JsonObject>(line)["data"]!.ToJsonString())).ToArray();

    [Theory]
    [InlineData("complete", false)]
    [InlineData("blocked", false)]
    [InlineData("blocked", true)]
    [InlineData("needsInput", true)]
    [InlineData("complete", true, true)]
    public async Task DeniedOrInvalidBusinessDecisionDoesNotStartPlanning(string status, bool approved, bool delegateBack = false)
    {
        using var f = new Fixture();
        f.Agents.OnRun = request => Task.FromResult(new AgentResult
        {
            Status = status, Approved = approved,
            Summary = "Cannot remove the owner's approval step.",
            Messages = delegateBack ? [new(AgentRole.Architect, "Decide for me")] : []
        });
        var error = await Assert.ThrowsAsync<AgentBlockedException>(() => f.Orchestrator.PlanAsync("proj1"));
        Assert.Equal(AgentRole.Ba, error.Role);
        Assert.Contains("owner's approval", error.Message);
        var only = Assert.Single(f.Agents.Calls);
        Assert.Equal(AgentRole.Ba, only.Role);
        Assert.Equal("business-decision", only.Purpose);
        Assert.Contains("READ_ONLY_CONSULTATION", only.Instructions);
        var state = f.Store.Load("proj1");
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Null(state.Plan);
        var messages = Messages(f);
        Assert.Equal(2, messages.Length);
        Assert.Equal(messages[0].Id, messages[1].ReplyTo);
        Assert.Contains("No business approval", messages[1].Body);
    }

    [Fact]
    public async Task EmptyBusinessDecisionDoesNotStartArchitectOrGrantTechnicalScope()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = " ", Approved = true });
        await Assert.ThrowsAsync<InvalidDataException>(() => team.ReviewScopeAsync(AgentRole.Developer, "task-101",
            f.Store.ProjectPath("proj1"), "Preserve customer records.", "Need access to import code.",
            new TaskScopeRequest(["src/import.cs"], "Import records"), CancellationToken.None));
        Assert.Equal(AgentRole.Ba, Assert.Single(f.Agents.Calls).Role);
    }

    [Theory]
    [InlineData("task-103")]
    [InlineData("deployment-recovery")]
    public async Task RepairRequiresAnIndependentDecisionForEachAssignment(string taskId)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1")) { SprintId = "sprint-0006" };
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var workspace = f.Store.ProjectPath("proj1");
        var handoff = await team.RecordHandoffAsync(AgentRole.Qa, AgentRole.Architect, taskId, "Cannot verify login");
        var choices = 0;
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Ba
            ? new AgentResult { Approved = ++choices == 1, Summary = "Keep the email login requirement." }
            : f.Agents.Default(request));
        await team.ExecuteAsync(AgentRole.Architect, taskId, workspace,
            "SELF FIX APPLICATION REPAIR. Resolve login while preserving accounts.", CancellationToken.None, handoff.Id);
        var messages = Messages(f);
        Assert.Equal(3, messages.Length);
        Assert.Equal((AgentRole.Architect, AgentRole.Ba, handoff.Id), (messages[1].From, messages[1].To, messages[1].ReplyTo));
        Assert.Equal((AgentRole.Ba, AgentRole.Architect, messages[1].Id), (messages[2].From, messages[2].To, messages[2].ReplyTo));
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal([AgentRole.Ba, AgentRole.Architect], calls.Select(r => r.Role));
        Assert.All(calls, r =>
        {
            Assert.Equal(workspace, r.WorkingDirectory);
            Assert.Equal(taskId, r.TaskId);
            Assert.Contains("Resolve login", r.Prompt);
        });
        Assert.Equal(messages[1].Id, calls[0].RelatedMessageId);
        Assert.Equal(handoff.Id, calls[1].RelatedMessageId);
        Assert.Contains("Keep the email login requirement", calls[1].Prompt);
        await Assert.ThrowsAsync<AgentBlockedException>(() => team.ExecuteAsync(AgentRole.Architect,
            taskId, workspace, "Remove required email.", CancellationToken.None));
        Assert.Equal(2, choices);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Architect);
    }

    [Fact]
    public async Task ArchitectQuestionToBaDoesNotRestartTheDecisionLoop()
    {
        using var f = new Fixture();
        int attempts = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Architect && ++attempts == 1
            ? new AgentResult { Status = "needsInput", Summary = "Need clarification.", Messages = [new(AgentRole.Ba, "What should the label be?")] }
            : f.Agents.Default(r));
        await f.Orchestrator.PlanAsync("proj1");
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal(["business-decision", "architecture-planning", "consultation", "architecture-planning"], calls.Select(r => r.Purpose));
        Assert.All(calls.Where(r => r.Role == AgentRole.Architect), r => Assert.Contains("BINDING BA DECISION", r.Prompt));
    }

    [Fact]
    public async Task BaQuestionToArchitectIsReadOnlyAndBounded()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        int attempts = 0;
        f.Agents.OnRun = r => Task.FromResult(r.Purpose == "business-research" && ++attempts == 1
            ? new AgentResult { Status = "needsInput", Summary = "Technical question.", Messages = [new(AgentRole.Architect, "Is email login supported?")] }
            : f.Agents.Default(r));
        var result = await team.ExecuteAsync(AgentRole.Ba, "business", f.Store.ProjectPath("proj1"), "Research.", CancellationToken.None);
        Assert.NotNull(result.BusinessResearch);
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal(["business-research", "business-decision", "consultation", "business-research"], calls.Select(r => r.Purpose));
        Assert.Contains("Is email login supported?", calls[1].Prompt);
        Assert.Contains("READ_ONLY_CONSULTATION", calls[1].Instructions);
        Assert.Contains("READ_ONLY_CONSULTATION", calls[2].Instructions);
        Assert.Contains("BINDING BA DECISION", calls[2].Prompt);
    }

    [Fact]
    public async Task QaConfigurationConsultationAlsoRequiresTheBusinessDecision()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba
            ? new AgentResult { Approved = true, Summary = "Keep email validation enforced." }
            : new AgentResult { Summary = "Use an isolated test email address." });
        await team.AdviseQaConfigurationAsync("task-103", f.Store.ProjectPath("proj1"), "Login expects an email.", CancellationToken.None);
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal(["business-decision", "consultation"], calls.Select(r => r.Purpose));
        Assert.Contains("Login expects an email.", calls[0].Prompt);
        Assert.Contains("Keep email validation enforced.", calls[1].Prompt);
        Assert.Equal([AgentRole.Qa, AgentRole.Architect, AgentRole.Ba, AgentRole.Architect], Messages(f).Select(m => m.From));
    }
}
