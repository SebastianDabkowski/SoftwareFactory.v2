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
    public async Task BugOnlySprintDoesNotAskBaToScheduleTheRepair()
    {
        using var f = new Fixture();
        new FeedbackInbox(f.Store).Submit("proj1", "bug", "Błąd po logowaniu", "Błąd 500", null, null);
        await f.Orchestrator.StartAsync("proj1", true);
        Assert.Contains(f.Agents.Calls, r => r is { TaskId: "sprint-planning", Role: AgentRole.Architect }
            && r.Prompt.Contains("500"));
        Assert.DoesNotContain(f.Agents.Calls, r => r is { TaskId: "sprint-planning", Role: AgentRole.Ba });
    }

    [Fact]
    public async Task EmptyArchitectDecisionDoesNotGrantTechnicalScope()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = " ", Approved = true });
        await Assert.ThrowsAsync<InvalidDataException>(() => team.ReviewScopeAsync(AgentRole.Developer, "task-101",
            f.Store.ProjectPath("proj1"), "Preserve customer records.", "Need access to import code.",
            new TaskScopeRequest(["src/import.cs"], "Import records"), CancellationToken.None));
        Assert.Equal(AgentRole.Architect, Assert.Single(f.Agents.Calls).Role);
    }

    [Theory]
    [InlineData("task-103")]
    [InlineData("deployment-recovery")]
    [InlineData("fitness-policy")]
    public async Task TechnicalAssignmentGoesStraightToArchitect(string taskId)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1")) { SprintId = "sprint-0006" };
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var workspace = f.Store.ProjectPath("proj1");
        var handoff = await team.RecordHandoffAsync(AgentRole.Qa, AgentRole.Architect, taskId, "Cannot verify login");
        await team.ExecuteAsync(AgentRole.Architect, taskId, workspace,
            "SELF FIX APPLICATION REPAIR. Resolve login while preserving accounts.", CancellationToken.None, handoff.Id);
        Assert.Equal(handoff, Assert.Single(Messages(f)));
        var call = Assert.Single(f.Agents.Calls);
        Assert.Equal(AgentRole.Architect, call.Role);
        Assert.Contains("READ_ONLY_CONSULTATION", call.Instructions);
        Assert.DoesNotContain("BINDING BA DECISION", call.Prompt);
        Assert.Equal(handoff.Id, call.RelatedMessageId);
    }

    private static AgentResult AskBusiness() => new()
    {
        Status = "needsInput", Summary = "Unresolved account rule.",
        Messages = [new(AgentRole.Ba, "Is an email required for buyer accounts?")]
    };

    [Fact]
    public async Task ArchitectDecidesWhetherToResumeAfterOneSpecificBusinessQuestion()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        const string taskId = "task-103";
        var workspace = f.Store.ProjectPath("proj1");
        var handoff = await team.RecordHandoffAsync(AgentRole.Qa, AgentRole.Architect, taskId, "Cannot verify login");
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba
            ? new AgentResult { Approved = true, Summary = "Keep the email login requirement." }
            : r.RelatedMessageId == handoff.Id ? AskBusiness()
            : new AgentResult { Approved = false, Summary = "The isolated preview has no test accounts." });
        var (business, result) = await team.DecideTechnicalAsync(taskId, workspace, "Resolve login.",
            CancellationToken.None, handoff.Id, "resume-verification");
        Assert.False(result.Approved);
        Assert.Contains("Keep the email login requirement", business);
        var messages = Messages(f);
        Assert.Equal(3, messages.Length);
        Assert.Equal((AgentRole.Architect, AgentRole.Ba, handoff.Id), (messages[1].From, messages[1].To, messages[1].ReplyTo));
        Assert.Equal((AgentRole.Ba, AgentRole.Architect, messages[1].Id), (messages[2].From, messages[2].To, messages[2].ReplyTo));
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal([AgentRole.Architect, AgentRole.Ba, AgentRole.Architect], calls.Select(r => r.Role));
        Assert.Equal(["resume-verification", "business-decision", "resume-verification"], calls.Select(r => r.Purpose));
        Assert.All(calls, r =>
        {
            Assert.Equal(workspace, r.WorkingDirectory);
            Assert.Equal(taskId, r.TaskId);
            Assert.Contains("Resolve login", r.Prompt);
        });
        Assert.Equal(handoff.Id, calls[0].RelatedMessageId);
        Assert.Equal(messages[1].Id, calls[1].RelatedMessageId);
        Assert.Equal(messages[2].Id, calls[2].RelatedMessageId);
        Assert.Contains("Is an email required for buyer accounts?", calls[1].Prompt);
        Assert.Contains("Keep the email login requirement", calls[2].Prompt);
    }

    [Theory]
    [InlineData("repeated", 3)]
    [InlineData("technical-delegation", 1)]
    [InlineData("multiple", 1)]
    [InlineData("approved-question", 1)]
    [InlineData("unfinished", 1)]
    [InlineData("different-plan", 1)]
    public async Task TechnicalDecisionRejectsInvalidOrRepeatedDelegation(string test, int calls)
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var question = AskBusiness();
        switch (test)
        {
            case "technical-delegation": question.Messages = [new(AgentRole.Developer, "Choose for me")]; break;
            case "multiple": question.Messages.Add(new(AgentRole.Ba, "Another decision")); break;
            case "approved-question": question.Approved = true; break;
            case "unfinished": question.Status = "complete"; break;
            case "different-plan": question.Status = "complete"; question.Approved = true; question.Messages = []; question.Plan = f.Plan; break;
        }
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba ? f.Agents.Default(r) : question);
        await Assert.ThrowsAsync<InvalidDataException>(() => team.DecideTechnicalAsync("task-103", f.Store.ProjectPath("proj1"),
            "Resolve login.", CancellationToken.None));
        Assert.Equal(calls, f.Agents.Calls.Count);
    }

    [Fact]
    public async Task ARealBusinessVetoBlocksTheRequestedFunctionalChange()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba
            ? new AgentResult { Summary = "Guest checkout cannot be introduced." } : AskBusiness());
        var error = await Assert.ThrowsAsync<AgentBlockedException>(() =>
            team.ExecuteAsync(AgentRole.Architect, "deployment-recovery", f.Store.ProjectPath("proj1"),
                "Check the account flow.", CancellationToken.None));
        Assert.Equal(AgentRole.Ba, error.Role);
        Assert.Equal([AgentRole.Architect, AgentRole.Ba], f.Agents.Calls.Select(r => r.Role));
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
        Assert.Equal(["business-research", "consultation", "business-research"], calls.Select(r => r.Purpose));
        Assert.Contains("Is email login supported?", calls[1].Prompt);
        Assert.Contains("READ_ONLY_CONSULTATION", calls[1].Instructions);
        Assert.DoesNotContain("BINDING BA DECISION", calls[1].Prompt);
    }

    [Fact]
    public async Task QaConfigurationConsultationIsTechnical()
    {
        using var f = new Fixture();
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Ba
            ? new AgentResult { Approved = true, Summary = "Keep email validation enforced." }
            : new AgentResult { Summary = "Use an isolated test email address." });
        await team.AdviseQaConfigurationAsync("task-103", f.Store.ProjectPath("proj1"), "Login expects an email.", CancellationToken.None);
        var calls = f.Agents.Calls.ToArray();
        Assert.Equal("consultation", Assert.Single(calls).Purpose);
        Assert.Contains("Login expects an email.", calls[0].Prompt);
        Assert.Equal([AgentRole.Qa, AgentRole.Architect], Messages(f).Select(m => m.From));
    }
}
