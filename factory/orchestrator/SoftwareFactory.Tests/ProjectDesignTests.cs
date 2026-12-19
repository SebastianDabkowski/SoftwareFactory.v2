using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ProjectDesignTests
{
    [Theory]
    [InlineData(null, null, "styl i jakie kolory")]
    [InlineData("minimalistyczny", null, "Jakich kolorów")]
    [InlineData(null, "turkus", "jakim stylu")]
    [InlineData("minimalistyczny", "invented color", "Jakich kolorów")]
    public async Task MissingPreferencesWaitForOwnerBeforePlanning(string? style, string? colors, string expected)
    {
        using var f = new Fixture();
        File.WriteAllText(f.Store.GoalPath("proj1"), $"Kalendarz wizyt. {style} {(colors == "turkus" ? colors : "")}");
        var requestCount = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role != AgentRole.DesignSystem) return Task.FromResult(f.Agents.Default(r));
            Assert.Contains("READ_ONLY_CONSULTATION", r.Instructions);
            Assert.Contains("BA context", r.Prompt);
            Assert.NotEqual(f.Store.ProjectPath("proj1"), r.WorkingDirectory);
            if (++requestCount == 1)
                return Task.FromResult(new AgentResult { Summary = "Need preferences",
                    DesignSystem = new() { StyleEvidence = style, ColorEvidence = colors } });
            Assert.Contains("wybierz za mnie", r.Prompt);
            return Task.FromResult(new AgentResult { Summary = "Design ready",
                DesignSystem = FakeAgents.Theme(style ?? "wybierz za mnie", colors == "turkus" ? colors : "wybierz za mnie") });
        };

        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.True(state.Design.WaitingForAnswer);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Contains(expected, state.Design.Question);
        Assert.Null(state.Plan);
        Assert.Empty(state.Sprints);
        var id = state.Design.RequestId!;
        Assert.Equal(id, (await f.Orchestrator.StartAsync("proj1", true, true)).Design.RequestId);
        Assert.Equal(2, f.Agents.Calls.Count);
        Assert.Throws<InvalidOperationException>(() => f.Store.AnswerDesign("proj1", "stale", "test"));
        Assert.Throws<ArgumentException>(() => f.Store.AnswerDesign("proj1", id, "  "));
        Assert.Throws<ArgumentException>(() => f.Store.AnswerDesign("proj1", id, new string('a', 2001)));
        using (f.Store.LockProject("proj1"))
            Assert.Throws<IOException>(() => f.Store.AnswerDesign("proj1", id, "test"));
        f.Store.AnswerDesign("proj1", id, "wybierz za mnie");
        Assert.Throws<InvalidOperationException>(() => f.Store.AnswerDesign("proj1", id, "another"));
        var completed = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, completed.Status);
        Assert.Equal(WorkStatus.Done, completed.Design.Status);
        Assert.Single(f.Agents.Calls, r => r.Purpose == "business-research");
        Assert.Equal(2, requestCount);
        Assert.Contains("#164064", completed.Design.Description);
        Assert.Contains(completed.Design.Description!, File.ReadAllText(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), DesignStage.Path)));
        Assert.All(f.Agents.Calls.Where(r => r.Role is AgentRole.Architect or AgentRole.Developer or AgentRole.Qa
            || r is { Role: AgentRole.Reviewer, TaskId: "task-101" }), r => Assert.Contains(completed.Design.Description!, r.Prompt));
    }

    [Fact]
    public async Task LaterAnswerCompletesPartialPreferencesAndStaleGoalIsRejected()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.DesignSystem
            ? new AgentResult { Summary = "Design", DesignSystem = FakeAgents.Theme("Editorial", "Blue") }
            : f.Agents.Default(r));
        var state = await f.Orchestrator.StartAsync("proj1", true);
        f.Store.AnswerDesign("proj1", state.Design.RequestId!, "Editorial");
        var second = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Contains("Jakich kolorów", second.Design.Question);
        Assert.NotEqual(second.Design.RequestId, state.Design.RequestId);
        f.Store.AnswerDesign("proj1", second.Design.RequestId!, "Blue");
        var complete = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(WorkStatus.Done, complete.Design.Status);
        Assert.Contains("Editorial", f.Agents.Calls.Last(r => r.Role == AgentRole.DesignSystem).Prompt);

        f.Store.CreateProject("other", "Calendar");
        var other = await f.Orchestrator.StartAsync("other", true);
        Assert.True(other.Design.WaitingForAnswer);
        Assert.Null(other.Design.Description);
        File.WriteAllText(f.Store.GoalPath("other"), "Editorial Blue");
        Assert.Throws<InvalidOperationException>(() => f.Store.AnswerDesign("other", other.Design.RequestId!, "Old answer"));
        var changed = await f.Orchestrator.StartAsync("other", true);
        Assert.Equal(1, changed.Design.Attempts);
        Assert.Equal(WorkStatus.Done, changed.Design.Status);
        Assert.Empty(changed.Design.PreviousAnswers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrontendAlwaysReceivesSameProjectDesignOnRetry(bool advanced)
    {
        using var f = new Fixture();
        f.Plan.Tasks[0].OwnedPaths = ["src/frontend", "tests/frontend"];
        var qa = 0;
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.FrontendDeveloper)
            {
                Assert.Contains("PROJECT DESIGN SYSTEM", r.Prompt);
                Assert.Contains("#164064", r.Prompt);
                Assert.True(File.Exists(FactoryStore.SafePath(r.WorkingDirectory, DesignStage.Path)));
                FactoryStore.AtomicWrite(FactoryStore.SafePath(r.WorkingDirectory, "tests/frontend/App.fixture.tsx"), $"// {qa}");
                return Task.FromResult(new AgentResult { Summary = "Applied shared tokens" });
            }
            if (r.Role == AgentRole.Qa && qa++ == 0)
                return Task.FromResult(new AgentResult { Summary = "Fix focus color", Approved = false });
            return Task.FromResult(f.Agents.Default(r));
        };
        if (advanced) await f.Orchestrator.PlanAsync("proj1");
        var result = advanced ? await f.Orchestrator.RunAsync("proj1", true) : await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, result.Status);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.FrontendDeveloper));
        await f.Orchestrator.StartAsync("proj1", true);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.DesignSystem);
    }

    [Fact]
    public async Task InvalidPaletteBlocksPlanningAndRetryPreservesBusinessWork()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.DesignSystem) result.DesignSystem!.Palette!["primary"] = "broken";
            return Task.FromResult(result);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.Equal(WorkStatus.Failed, f.Store.Load("proj1").Design.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.StartAsync("proj1", true));
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Architect);
        f.Agents.OnRun = null;
        var state = await f.Orchestrator.StartAsync("proj1", true, true);
        Assert.Equal(WorkStatus.Done, state.Design.Status);
        Assert.Single(f.Agents.Calls, r => r.Purpose == "business-research");
        var task = new WorkItem { Id = "write-design", ProjectWideAccess = true };
        var snapshot = new WorkspaceManager(f.Store).Create(state.Name, task);
        File.WriteAllText(FactoryStore.SafePath(snapshot.Root, DesignStage.Path), "override");
        Assert.Throws<UnownedPathException>(() => WorkspaceManager.Changes(snapshot, task));
    }

    [Fact]
    public async Task ExistingThemeMustBelongToThisProjectAndCannotComeFromGeneratedReports()
    {
        using var f = new Fixture();
        File.WriteAllText(f.Store.GoalPath("proj1"), "Extend the appointment calendar");
        const string theme = "src/styles/theme.css";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), theme), ":root { --primary: #164064; }");
        var snapshot = new WorkspaceManager(f.Store).Create("proj1", new WorkItem { Id = "check-source" });
        var proposal = FakeAgents.Theme("file:" + theme, "file:docs/goal.md");
        Assert.Contains("Jakich kolorów", proposal.MissingPreferences(f.Store.Load("proj1"), snapshot));
        proposal.ColorEvidence = "file:../other/src/styles/theme.css";
        Assert.Contains("Jakich kolorów", proposal.MissingPreferences(f.Store.Load("proj1"), snapshot));
        proposal.ColorEvidence = "file:" + theme;
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.DesignSystem
            ? new AgentResult { Summary = "Reused existing theme", DesignSystem = proposal }
            : f.Agents.Default(r));
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Contains("primary — #164064", state.Design.Description);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.DesignSystem);
    }

    [Fact]
    public async Task ReplacingGoalBeforeFirstImplementationDiscardsOldTheme()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Design = new() { Status = WorkStatus.Done, Description = "Previous palette" };
        f.Store.Save(state);
        var path = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), DesignStage.Path);
        Assert.True(File.Exists(path));
        File.WriteAllText(f.Store.GoalPath("proj1"), "New booking app without visual guidelines");
        var updated = await f.Orchestrator.StartAsync("proj1", true);
        Assert.True(updated.Design.WaitingForAnswer);
        Assert.Null(updated.Design.Description);
        Assert.False(File.Exists(path));
        Assert.DoesNotContain("Previous palette", Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.DesignSystem).Prompt);
    }

    [Fact]
    public async Task NonVisualProjectNeedsNoPalette()
    {
        using var f = new Fixture();
        File.WriteAllText(f.Store.GoalPath("proj1"), "REST API only, no UI.");
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.DesignSystem
            ? new AgentResult { Summary = "API only", DesignSystem = new() { NoUi = true } }
            : f.Agents.Default(r));
        var state = await f.Orchestrator.StartAsync("proj1", true);
        Assert.True(state.Design.NoUi);
        Assert.False(state.Design.WaitingForAnswer);
        Assert.Null(state.Design.Description);
        Assert.Equal(ProjectStatus.Completed, state.Status);
    }
}
