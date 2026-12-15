using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class SprintNameTests
{
    [Fact]
    public async Task PersistsPlannedNameSeparatelyFromIdAndGoal()
    {
        using var f = new Fixture();
        f.Agents.OnRun = request =>
        {
            var response = f.Agents.Default(request);
            if (response.SprintProposal is { } proposal) proposal.Name = "  Eksport\n faktur do PDF. ";
            return Task.FromResult(response);
        };
        await f.Orchestrator.StartAsync("proj1", true);
        var sprint = Assert.Single(f.Store.Load("proj1").Sprints);
        Assert.Equal("sprint-0001", sprint.Id);
        Assert.Equal("Eksport faktur do PDF", sprint.Name);
        Assert.NotEqual(sprint.Name, sprint.Goal);
        Assert.Contains("Eksport faktur do PDF", File.ReadAllText(Path.Combine(f.Store.ProjectPath("proj1"), "docs/sprints/sprint-0001.md")));
    }

    [Fact]
    public void HistoricalCorrectionsPreferTheOriginalTaskAndIgnoreGenericLabels()
    {
        var state = new ProjectState { Plan = new() { Tasks = [Fixture.Task("task-101")] } };
        var sprint = new SprintRecord { Name = "MVP", Kind = SprintKind.Correction, TaskIds = ["task-101"],
            Report = new() { Tasks = [new("task-101", "Import kontaktów", "", WorkStatus.Done, null, new())] } };
        Assert.Equal("Poprawki · Import kontaktów", SprintNames.Display(state, sprint));
        sprint.Name = null;
        sprint.Goal = "Wznowienie QA po usunięciu blokady środowiska dla task-101.";
        Assert.Equal("Ponowne testy QA · Import kontaktów", SprintNames.Display(state, sprint));
        Assert.Null(sprint.Name);
    }

    [Fact]
    public void AutomaticDeploymentAndMissingTasksHaveBoundedNames()
    {
        var sprint = new SprintRecord { AutomaticDeploymentRecovery = true };
        Assert.Equal("Ponowna weryfikacja wdrożenia", SprintNames.Display(new(), sprint));
        sprint.AutomaticDeploymentRecovery = false;
        sprint.Goal = "Przygotowanie zestawienia " + new string('a', 100);
        var name = SprintNames.Display(new(), sprint);
        Assert.StartsWith("Przygotowanie zestawienia", name);
        Assert.InRange(name.Length, 1, 72);
    }
}
