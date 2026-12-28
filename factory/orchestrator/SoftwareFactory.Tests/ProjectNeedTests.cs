using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ProjectNeedTests
{
    private const string Description = "Klient chce widzieć swoje bilety po zakupie.";
    private const string Objective = "Klient ma dostęp do kupionych biletów.";
    private const string Requirement = "Klient może wyświetlić własną historię biletów.";
    private const string Acceptance = "Po zakupie klient widzi swój bilet i nie widzi cudzych.";
    private static NeedDecision Approve(string id) =>
        new(id, FeedbackOutcome.Accepted, "Ograniczamy dostęp do właściciela.", Objective, Requirement, Acceptance);

    private static SprintPlanningInput Input(AgentRequest r) =>
        Json.Parse<SprintPlanningInput>(r.Prompt.Split("INPUT_JSON:\n", StringSplitOptions.None)[1]);

    private static FactoryOrchestrator Runner(Fixture f) => new(f.Store,
        new FactoryOptions { MaxTasksPerSprint = 1, MaxSprints = 4 }, f.Agents, f.Commands);

    private static PanelSubmission Add(Fixture f, string text = Description) =>
        new FeedbackInbox(f.Store).Submit("proj1", "need", "Potrzeba projektowa", text, null, null);

    [Fact]
    public async Task NeedDuringExecutionReachesBusinessReviewThenImplementationWithoutResettingTheProject()
    {
        using var f = new Fixture();
        var goal = f.Store.ReadGoal("proj1");
        var root = f.Store.ProjectPath("proj1");
        PanelSubmission? submitted = null;
        var approved = false;
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r is { Role: AgentRole.Developer, TaskId: "task-101" })
            {
                submitted = Add(f);
                Assert.Single(f.Store.Load("proj1").Plan!.Tasks);
                Assert.Equal(goal, f.Store.ReadGoal("proj1"));
            }
            if (r.TaskId == "sprint-planning" && Input(r).Notes.Count > 0)
            {
                var note = Assert.Single(Input(r).Notes);
                Assert.Equal(Description, note.Submission?.Description);
                if (r.Role == AgentRole.Ba)
                {
                    Assert.Contains("needDecisions", r.Instructions);
                    Assert.Contains("READ_ONLY_CONSULTATION", r.Instructions);
                    result.NeedDecisions = [Approve(note.Id)];
                    approved = true;
                }
                if (r.Role == AgentRole.Architect)
                {
                    Assert.True(approved);
                    Assert.Contains("Binding BA needDecisions", r.Prompt);
                    Assert.Contains("READ_ONLY_CONSULTATION", r.Instructions);
                    var task = Fixture.Task("task-102", ["task-101"]);
                    task.AcceptanceCriteria = [Acceptance];
                    var proposal = result.SprintProposal!;
                    proposal.NewTasks = [task];
                    proposal.TaskIds = [task.Id];
                    proposal.FeedbackDecisions = [new() { NoteId = note.Id, Outcome = FeedbackOutcome.Accepted,
                        TaskIds = [task.Id], Reason = "Dodajemy historię biletów." }];
                }
            }
            return Task.FromResult(result);
        };
        var state = await Runner(f).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var receipt = Assert.Single(state.Feedback.Receipts);
        Assert.Equal(submitted!.Id, Assert.Single(receipt.Notes).Submission!.Id);
        Assert.Equal("task-102", Assert.Single(receipt.NewTaskIds));
        Assert.Equal("sprint-0002", receipt.SprintId);
        Assert.True(receipt.MarkerWritten);
        Assert.Equal(2, state.Plan!.Tasks.Count);
        Assert.All(state.Plan.Tasks, t => Assert.Equal(WorkStatus.Done, t.Status));
        Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Developer, TaskId: "task-101" });
        Assert.StartsWith(goal, state.Goal);
        Assert.Contains(Objective, state.Goal);
        Assert.Equal(state.Goal, f.Store.ReadGoal("proj1"));
        Assert.Equal(state.Goal, File.ReadAllText(Path.Combine(root, "docs/goal.md")).Trim());
        var context = state.Business.Research!.Context;
        Assert.Contains("BA context", context);
        Assert.Contains(Requirement, context);
        Assert.Contains(Acceptance, File.ReadAllText(Path.Combine(root, "docs/business/context.md")));
        var implementation = Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Developer, TaskId: "task-102" });
        Assert.Contains(Objective, implementation.Prompt);
        Assert.Contains(Requirement, implementation.Prompt);
        Assert.Contains(submitted.Id, implementation.Prompt);
        var again = await Runner(f).StartAsync("proj1", true);
        Assert.Equal(state.Goal, again.Goal);
        Assert.Single(again.Feedback.Receipts);
        Assert.Equal(2, again.Plan!.Tasks.Count);
    }

    [Fact]
    public async Task ClarificationDoesNotChangeTheGoalOrAddWork()
    {
        using var f = new Fixture();
        var goal = f.Store.ReadGoal("proj1");
        Add(f);
        var reviews = 0;
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.TaskId == "sprint-planning" && r.Role == AgentRole.Ba && ++reviews == 2)
                result.NeedDecisions = [new(Assert.Single(Input(r).Notes).Id, FeedbackOutcome.NeedsClarification, "Jak długo przechowywać historię?")];
            if (result.SprintProposal is { } p)
                Assert.Single(p.FeedbackDecisions).Outcome = FeedbackOutcome.NeedsClarification;
            return Task.FromResult(result);
        };
        var state = await Runner(f).StartAsync("proj1", true);
        Assert.Equal(2, reviews);
        Assert.Equal(goal, f.Store.ReadGoal("proj1"));
        Assert.Single(state.Plan!.Tasks);
        var receipt = Assert.Single(state.Feedback.Receipts);
        Assert.Empty(receipt.NewTaskIds);
        Assert.Equal(FeedbackOutcome.NeedsClarification, Assert.Single(receipt.NeedDecisions!).Outcome);
    }

    [Fact]
    public async Task ArchitectCannotScheduleANeedAgainstTheBusinessDecision()
    {
        using var f = new Fixture();
        Add(f);
        var goal = f.Store.ReadGoal("proj1");
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.TaskId == "sprint-planning" && r.Role == AgentRole.Ba)
                result.NeedDecisions = [new(Assert.Single(Input(r).Notes).Id, FeedbackOutcome.NotRelevant, "Poza zakresem.")];
            if (result.SprintProposal is { } p)
            {
                var decision = Assert.Single(p.FeedbackDecisions);
                decision.Outcome = FeedbackOutcome.Accepted;
                decision.TaskIds = ["task-101"];
            }
            return Task.FromResult(result);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Runner(f).StartAsync("proj1", true));
        var state = f.Store.Load("proj1");
        Assert.Empty(state.Feedback.Receipts);
        Assert.True(new FeedbackInbox(f.Store).HasUnread(state));
        Assert.Equal(goal, state.Goal);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Developer);
    }

    [Fact]
    public void InterruptedGoalProjectionIsRecoverableAndDoesNotOverwriteManualEdits()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Business.Research = new() { Context = "Original" };
        Add(f);
        var receipt = new FeedbackInbox(f.Store).Capture(state)!;
        var review = new NeedReview(receipt);
        var note = Assert.Single(receipt.Notes);
        review.Bind([Approve(note.Id)]);
        review.Apply(f.Store, state, new() { FeedbackDecisions = [new() { NoteId = note.Id, Outcome = FeedbackOutcome.Accepted }] });
        state.Feedback.Receipts.Add(receipt);
        f.Store.SaveStateSnapshot(state);
        NeedReview.PublishGoal(f.Store, f.Store.Load("proj1"));
        Assert.Equal(state.Goal, f.Store.ReadGoal("proj1"));
        File.WriteAllText(f.Store.GoalPath("proj1"), "Manual edit");
        Assert.Throws<IOException>(() => NeedReview.PublishGoal(f.Store, state));
        Assert.Equal("Manual edit", f.Store.ReadGoal("proj1"));
    }
}
