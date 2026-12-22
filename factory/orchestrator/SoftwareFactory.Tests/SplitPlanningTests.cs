using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class SplitPlanningTests
{
    private static string Checkpoint(Fixture f) => Path.Combine(f.Store.ProjectPath("proj1"), ".factory", "planning-parts.json");
    private static string Events(Fixture f) => File.ReadAllText(Path.Combine(f.Store.HistoryPath("proj1"), "events.jsonl"));
    private static void PreviousLimit(Fixture f)
    {
        var state = f.Store.Load("proj1");
        state.Status = ProjectStatus.Blocked;
        state.Business.Status = WorkStatus.Done;
        state.Business.Research = new() { Context = "Existing research" };
        state.Error = PiAgentRunner.OutputLimitError;
        f.Store.Save(state);
    }

    private static AgentResult Outline(int count = 5) => new()
    {
        Summary = "Overview",
        DomainGlossary = [new("Zlecenie", "Praca powierzona wykonawcy.")],
        ArchitectureDecisions = [new("API", "Zlecenie", "Contract", ["Pro"], ["Con"], "Effect", DomainTerms: ["Zlecenie"])],
        Plan = new()
        {
            Architecture = "Shared API",
            Tasks = Enumerable.Range(1, count).Select(i => new WorkItem
            {
                Id = $"t{i}", Title = $"Feature {i}", DependsOn = i == 1 ? [] : [$"t{i - 1}"]
            }).ToList(),
            Verification = [new("dotnet", ["test"])]
        }
    };

    private static string[] Ids(AgentRequest r) => r.Prompt.Split("REQUESTED IDS: ")[1].Split('\n')[0].Split(", ");
    private static AgentResult Details(AgentRequest r) => new()
    {
        Summary = "Details", ArchitectureDecisions = [],
        Plan = new()
        {
            Tasks = Ids(r).Reverse().Select(id =>
            {
                var t = Fixture.Task(id, id == "t1" ? [] : [$"t{int.Parse(id[1..]) - 1}"]);
                t.ProjectWideAccess = true;
                t.Status = WorkStatus.Done;
                return t;
            }).ToList()
        }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialOrPreviouslySavedLimitSplitsWithOneBaDecisionAndPublishesOnlyCompletePlan(bool previous)
    {
        using var f = new Fixture();
        if (previous) PreviousLimit(f);
        var sizes = new List<int>();
        f.Agents.OnRun = r =>
        {
            Assert.Null(f.Store.Load("proj1").Plan);
            if (r.Role == AgentRole.Ba) return Task.FromResult(f.Agents.Default(r));
            Assert.Contains("BINDING BA DECISION", r.Prompt);
            if (r.Purpose == "architecture-planning") throw new InvalidDataException(PiAgentRunner.OutputLimitError);
            Assert.Contains("READ_ONLY_CONSULTATION", r.Instructions);
            if (r.Purpose == SplitPlanning.Outline) return Task.FromResult(Outline());
            Assert.Equal(SplitPlanning.Part, r.Purpose);
            Assert.Contains("Zlecenie", r.Prompt);
            sizes.Add(Ids(r).Length);
            if (sizes.Count == 1) throw new InvalidDataException(PiAgentRunner.OutputLimitError);
            return Task.FromResult(Details(r));
        };
        var result = await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(ProjectStatus.Planned, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(new[] { 3, 2, 2, 1 }, sizes);
        var tasks = result.Plan!.Tasks;
        Assert.Equal(new[] { "t1", "t2", "t3", "t4", "t5" }, tasks.Select(t => t.Id));
        Assert.Equal("t3", Assert.Single(tasks[3].DependsOn));
        Assert.Equal("Feature 4", tasks[3].Title);
        Assert.Equal("dotnet", Assert.Single(result.Plan.Verification).FileName);
        Assert.All(tasks, t => { Assert.False(t.ProjectWideAccess); Assert.Equal(WorkStatus.Pending, t.Status); });
        var architects = f.Agents.Calls.Where(r => r.Role == AgentRole.Architect).ToList();
        Assert.Equal(previous ? 0 : 1, architects.Count(r => r.Purpose == "architecture-planning"));
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Ba);
        Assert.Single(architects.Select(r => r.RelatedMessageId).Distinct());
        Assert.False(File.Exists(Checkpoint(f)));
        Assert.Contains("planning.part.reduced", Events(f));
        Assert.DoesNotContain("planning.failed", Events(f));
    }

    [Fact]
    public async Task FailedLastPartCanResumeWithoutRepeatingCompletedTasksAndRequiresBaApproval()
    {
        using var f = new Fixture();
        PreviousLimit(f);
        f.Agents.OnRun = r => Task.FromResult(r.Purpose switch
        {
            SplitPlanning.Outline => Outline(4),
            SplitPlanning.Part when Ids(r)[0] == "t1" => Details(r),
            SplitPlanning.Part => throw new InvalidDataException(PiAgentRunner.OutputLimitError),
            _ => f.Agents.Default(r)
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.PlanAsync("proj1"));
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Purpose == SplitPlanning.Part));
        Assert.Null(f.Store.Load("proj1").Plan);
        Assert.True(File.Exists(Checkpoint(f)));
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "Approval withheld", Approved = false });
        await Assert.ThrowsAsync<AgentBlockedException>(() => f.Orchestrator.PlanAsync("proj1"));
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Ba)
            {
                Assert.Contains("Review this saved outline", r.Prompt);
                return Task.FromResult(f.Agents.Default(r));
            }
            Assert.Equal("t4", Assert.Single(Ids(r)));
            return Task.FromResult(Details(r));
        };
        var result = await f.Orchestrator.PlanAsync("proj1");
        Assert.Equal(4, result.Plan!.Tasks.Count);
        Assert.Single(f.Agents.Calls, r => r.Purpose == SplitPlanning.Outline);
        Assert.False(File.Exists(Checkpoint(f)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("dependency")]
    [InlineData("path")]
    [InlineData("test")]
    [InlineData("cycle")]
    public async Task InvalidDetailsOrGraphCannotPublishAndNewGoalDiscardsCheckpoint(string defect)
    {
        using var f = new Fixture();
        PreviousLimit(f);
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Ba) return Task.FromResult(f.Agents.Default(r));
            var answer = r.Purpose == SplitPlanning.Outline ? Outline(3) : Details(r);
            var tasks = answer.Plan!.Tasks;
            if (defect == "cycle") tasks[0].DependsOn = ["t3"];
            if (r.Purpose == SplitPlanning.Part)
                switch (defect)
                {
                    case "missing": tasks.RemoveAt(0); break;
                    case "duplicate": tasks[1].Id = tasks[0].Id; break;
                    case "dependency": tasks[0].DependsOn = []; break;
                    case "path": tasks[1].OwnedPaths = [".factory/state.json"]; break;
                    case "test": tasks[1].Verification = []; break;
                }
            return Task.FromResult(answer);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.PlanAsync("proj1"));
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Purpose == (defect == "cycle" ? SplitPlanning.Outline : SplitPlanning.Part)));
        Assert.Null(f.Store.Load("proj1").Plan);
        Assert.Empty(f.Commands.Calls);
        File.WriteAllText(f.Store.GoalPath("proj1"), "Changed project");
        f.Agents.OnRun = null;
        Assert.Single((await f.Orchestrator.PlanAsync("proj1")).Plan!.Tasks);
        Assert.False(File.Exists(Checkpoint(f)));
    }

    [Fact]
    public async Task UnrelatedFailuresDoNotStartSplitPlanning()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => r.Role == AgentRole.Architect
            ? throw new InvalidDataException("Invalid response") : Task.FromResult(f.Agents.Default(r));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Orchestrator.PlanAsync("proj1"));
        Assert.False(File.Exists(Checkpoint(f)));
        Assert.Equal(2, f.Agents.Calls.Count);
    }
}
