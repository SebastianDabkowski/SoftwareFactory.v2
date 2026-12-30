using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ArchitectureDecisionTests
{
    private static readonly ArchitectureDecision Entry = new("Kolejka", "Długi import", "Praca w tle",
        ["Krótki czas odpowiedzi"], ["Dodatkowa usługa"], "Monitorujemy kolejkę", ["task-101"]);

    [Fact]
    public void CompleteDesignRequiresRealTradeoffsButRoutineSchedulingMayHaveNoDecisions()
    {
        var request = new AgentRequest(AgentRole.Architect, "planning", ".", "", "") { Purpose = "architecture-planning" };
        var result = new AgentResult();
        Assert.False(ArchitectureDecision.ValidReport(request, result));
        result.ArchitectureDecisions = [];
        Assert.False(ArchitectureDecision.ValidReport(request, result));
        Assert.True(ArchitectureDecision.ValidReport(request with { Purpose = "sprint-planning" }, result));
        result.ArchitectureDecisions.Add(Entry);
        Assert.True(ArchitectureDecision.ValidReport(request, result));
        result.ArchitectureDecisions.Add(Entry with { Cons = [" "] });
        Assert.False(ArchitectureDecision.ValidReport(request, result));
        Assert.True(ArchitectureDecision.ValidReport(request, new() { Status = "blocked" }));
    }

    [Fact]
    public async Task MissingRecordGetsOneCorrectionRequestAndCannotSilentlyPass()
    {
        using var f = new Fixture();
        var history = f.Store.HistoryPath("proj1");
        using var journal = new EventJournal(history);
        var runner = new PiAgentRunner(new FactoryOptions
        {
            PiCliPath = Path.Combine(AppContext.BaseDirectory, "FakePi.mjs"), AgentTimeoutSeconds = 20
        });
        var request = new AgentRequest(AgentRole.Architect, "planning", f.Store.ProjectPath("proj1"),
            "Test instructions", "no-report") { Purpose = "architecture-planning" };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => runner.RunAsync(request, journal, default));
        Assert.Contains("architectureDecisions", error.Message);
        Assert.Single(File.ReadLines(Path.Combine(history, "events.jsonl")), line => line.Contains("agent.adr.retry"));
    }

    [Fact]
    public async Task TechnicalArchitectReportSurvivesParsingAndJournalWithoutBusinessRoundTrip()
    {
        using var f = new Fixture();
        var history = f.Store.HistoryPath("proj1");
        using var journal = new EventJournal(history) { SprintId = "sprint-0001" };
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        var json = Json.Serialize(new AgentResult { Summary = "Queue", ArchitectureDecisions = [Entry with { DomainTerms = ["Import"] }],
            DomainGlossary = [new("Import", "Przeniesienie katalogu produktów z pliku dostawcy.")] });
        f.Agents.OnRun = request => Task.FromResult(request.Role == AgentRole.Architect
            ? PiAgentRunner.ParseResult(json) : f.Agents.Default(request));
        await team.ExecuteAsync(AgentRole.Architect, "task-101", f.Store.ProjectPath("proj1"), "Design", default);
        var call = Assert.Single(f.Agents.Calls);
        Assert.Equal(AgentRole.Architect, call.Role);
        Assert.Contains("architectureDecisions", call.Instructions);
        var row = Assert.Single(File.ReadLines(Path.Combine(history, "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)),
            x => x.GetProperty("kind").GetString() == "agent.response" && x.GetProperty("agent").GetString() == "Architect");
        Assert.Equal("task-101", row.GetProperty("taskId").GetString());
        Assert.Equal("sprint-0001", row.GetProperty("sprintId").GetString());
        Assert.Equal(call.InvocationId, row.GetProperty("invocationId").GetString());
        Assert.Equal(Entry.Decision, row.GetProperty("data").GetProperty("architectureDecisions")[0].GetProperty("decision").GetString());
    }
}
