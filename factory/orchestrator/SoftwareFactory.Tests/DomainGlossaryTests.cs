using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DomainGlossaryTests
{
    private static readonly DomainTerm Ticket = new("Bilet", "Prawo do wejścia na wydarzenie.", ["Wejściówka"]);
    private static readonly DomainTerm Event = new("Wydarzenie", "Spotkanie objęte sprzedażą biletów.");
    private static readonly ArchitectureDecision Entry = new("Jednorazowe wejście", "Bilet uprawnia do jednego wejścia.",
        "Zapisujemy pierwszą kontrolę atomowo.", ["Brak powtórnego wejścia"], ["Wymagany dostęp do bazy"],
        "Ponowna kontrola wymaga obsługi wyjątku.", ["task-101"], ["Bilet"]);

    [Fact]
    public async Task InitialPlanningPublishesTheTermsDefinedAlongsideTheFirstDecision()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        Assert.Null(DomainGlossary.Read(root));
        f.Agents.OnRun = request =>
        {
            var result = f.Agents.Default(request);
            if (request is { Role: AgentRole.Architect, TaskId: "planning" })
            {
                Assert.Empty(request.Glossary!.Terms);
                Assert.Contains("domainTerms", request.Instructions);
                result.DomainGlossary = [Ticket];
                result.ArchitectureDecisions = [Entry];
            }
            return Task.FromResult(result);
        };

        await f.Orchestrator.PlanAsync("proj1");

        var stored = Assert.IsType<DomainGlossary>(DomainGlossary.Read(root));
        Assert.NotEqual(default, stored.UpdatedAt);
        var term = Assert.Single(stored.Terms);
        Assert.Equal(Ticket.Term, term.Term);
        Assert.Equal(Ticket.Definition, term.Definition);
        Assert.Equal(Ticket.Aliases, term.Aliases);
        var report = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Path.Combine(root, DomainGlossary.ReportPath)));
        Assert.Contains(Ticket.Definition, report);
        Assert.Contains("Wejściówka", report);
    }

    [Fact]
    public async Task ManualRefreshRequiresExecutionAndBindingBaAndFeedsLaterPlanningWithoutStartingASprint()
    {
        using var f = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Orchestrator.RefreshDomainGlossaryAsync("proj1", false));
        Assert.Empty(f.Agents.Calls);
        const string decision = "Only one admission is allowed.";
        const string revised = "Jednorazowe prawo wstępu.";
        f.Agents.OnRun = request =>
        {
            if (request.Purpose == "business-decision")
                return Task.FromResult(new AgentResult { Summary = decision, Approved = true });
            if (request.Purpose == DomainGlossary.Assignment)
                return Task.FromResult(new AgentResult
                {
                    Summary = "Vocabulary reviewed", ArchitectureDecisions = [],
                    DomainGlossary = request.Glossary!.Terms.Count == 0 ? [Ticket, Event] : [new("Bilet", revised)]
                });
            var result = f.Agents.Default(request);
            if (request is { Role: AgentRole.Architect, TaskId: "planning" })
                result.ArchitectureDecisions = [Entry];
            return Task.FromResult(result);
        };

        await f.Orchestrator.RefreshDomainGlossaryAsync("proj1", true);
        Assert.Collection(f.Agents.Calls,
            ba => Assert.Equal(AgentRole.Ba, ba.Role),
            architect =>
            {
                Assert.Equal(AgentRole.Architect, architect.Role);
                Assert.Contains(decision, architect.Prompt);
                Assert.Contains("READ_ONLY_CONSULTATION", architect.Instructions);
            });
        var merged = await f.Orchestrator.RefreshDomainGlossaryAsync("proj1", true);
        Assert.Equal(2, merged.Terms.Count);
        Assert.Null(f.Store.Load("proj1").Plan);
        Assert.Empty(f.Store.Load("proj1").Sprints);
        Assert.Empty(f.Commands.Calls);

        await f.Orchestrator.PlanAsync("proj1");
        var later = Assert.Single(f.Agents.Calls, r => r is { Role: AgentRole.Architect, TaskId: "planning" });
        var ticket = Assert.Single(later.Glossary!.Terms, t => t.Term == Ticket.Term);
        Assert.Equal(revised, ticket.Definition);
        Assert.Equal(Ticket.Aliases, ticket.Aliases);
        Assert.Contains(Event.Term, later.Prompt);
        Assert.Contains(Ticket.Term, later.Prompt);
    }

    [Fact]
    public void NewDecisionsMustNameAndUsePreferredTermsWhileLegacyRecordsRemainReadable()
    {
        var request = new AgentRequest(AgentRole.Architect, "planning", ".", "", "")
        {
            Purpose = "architecture-planning", Glossary = new(DateTimeOffset.UtcNow, [Ticket, Event])
        };
        bool Valid(ArchitectureDecision entry) =>
            DomainGlossary.ValidResponse(request, new() { ArchitectureDecisions = [entry] });

        var legacy = Json.Parse<ArchitectureDecision>(Json.Serialize(Entry with { DomainTerms = null }));
        Assert.True(legacy.IsComplete());
        Assert.Null(legacy.DomainTerms);
        Assert.False(Valid(legacy));
        Assert.False(Valid(Entry with { DomainTerms = [] }));
        Assert.False(Valid(Entry with { DomainTerms = ["Kontrola"], Title = "Kontrola" }));
        Assert.False(Valid(Entry with { DomainTerms = ["Wejściówka"], Title = "Wejściówka" }));
        Assert.False(Valid(Entry with { DomainTerms = ["Bilet", "Wydarzenie"] }));
        Assert.False(Valid(Entry with { Context = "Biletomat przyjmuje płatności." }));
        Assert.True(Valid(Entry));
    }

    [Fact]
    public void AmbiguousAliasesAndConflictingStaleUpdatesCannotReplaceTheStoredGlossary()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        DomainGlossary.Publish(root, DomainGlossary.Empty, new() { DomainGlossary = [Ticket] });
        var current = DomainGlossary.Read(root)!;
        var request = new AgentRequest(AgentRole.Architect, "planning", root, "", "") { Glossary = current };
        Assert.False(DomainGlossary.ValidResponse(request,
            new() { DomainGlossary = [Event with { Aliases = ["wejściówka"] }] }));
        Assert.False(DomainGlossary.ValidResponse(request,
            new() { DomainGlossary = [Event with { Aliases = ["BILET"] }] }));
        Assert.Throws<InvalidDataException>(() => DomainGlossary.Publish(root, DomainGlossary.Empty,
            new() { DomainGlossary = [Ticket with { Definition = "Konflikt." }] }));
        Assert.Equal(Ticket.Definition, Assert.Single(DomainGlossary.Read(root)!.Terms).Definition);
    }

    [Fact]
    public async Task NonArchitectCannotPublishTermsOrTakeOwnershipOfTheReport()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var team = new AgentCoordinator(f.Store, new FactoryOptions(), f.Agents, journal);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult { Summary = "Proposed term", DomainGlossary = [Ticket] });
        await team.ExecuteAsync(AgentRole.Developer, "task-101", root, "Implement", default);
        Assert.Null(DomainGlossary.Read(root));
        Assert.False(File.Exists(Path.Combine(root, DomainGlossary.ReportPath)));
        Assert.False(PlanValidator.IsTaskPath(DomainGlossary.ReportPath));
        Assert.False(PlanValidator.IsImportSource(DomainGlossary.ReportPath));
    }
}
