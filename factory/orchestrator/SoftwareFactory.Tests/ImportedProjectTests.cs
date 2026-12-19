using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ImportedProjectTests
{
    private const string Summary = "Obecny sklep obsługuje koszyk w web/cart.ts.";

    private static Fixture Imported(string evidence = "web/cart.ts")
    {
        var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".factory/import.json"), """{"fileCount":2}""");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "web/cart.ts"), "export const cart = [];");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "package.json"), "{}");
        fixture.Plan.Tasks[0].OwnedPaths = ["web/cart.ts", "package.json"];
        fixture.Agents.OnRun = request =>
        {
            if (request.Purpose == "import-analysis")
            {
                Assert.False(Directory.Exists(Path.Combine(request.WorkingDirectory, ".factory")));
                Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "web/cart.ts")));
                return Task.FromResult(new AgentResult { Summary = Summary, Evidence = [evidence] });
            }
            if (request.Role == AgentRole.Developer)
            {
                File.AppendAllText(Path.Combine(request.WorkingDirectory, "web/cart.ts"), "\nexport const total = 0;");
                return Task.FromResult(new AgentResult { Summary = "Added cart total" });
            }
            return Task.FromResult(fixture.Agents.Default(request));
        };
        return fixture;
    }

    [Fact]
    public async Task ImportedCodeIsAnalyzedBeforeRequirementsPlanDevelopmentQaSnykAndDeployment()
    {
        using var fixture = Imported();
        var root = fixture.Store.ProjectPath("proj1");
        var original = SprintReports.SourceFingerprint(root);
        fixture.Commands.OnRun = (command, directory) =>
        {
            if (command.Arguments.Contains("--all-projects")) return new(3, "Unsupported manifest");
            if (command.Arguments.Any(arg => arg.StartsWith("--sarif-file-output=")))
            {
                Assert.True(File.Exists(Path.Combine(directory, "web/cart.ts")));
                Assert.False(Directory.Exists(Path.Combine(directory, ".factory")));
                Assert.False(File.Exists(Path.Combine(directory, "goal.md")));
                return new(2, "Unsupported project");
            }
            return new(0, "Test double");
        };
        var options = new FactoryOptions { CodeQuality = new()
        {
            Enabled = true, AgentEnabled = false, SnykMode = SnykMode.Report, SnykExecutable = "dotnet"
        } };
        var engine = new FactoryOrchestrator(fixture.Store, options, fixture.Agents, fixture.Commands);
        var state = await engine.StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        var calls = fixture.Agents.Calls.ToArray();
        Assert.Equal("import-analysis", calls[0].Purpose);
        Assert.Equal("import-requirements", calls[1].Purpose);
        Assert.All(calls.Take(2), request => Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions));
        Assert.Contains(Summary, calls[1].Prompt);
        Assert.Equal("design-system", calls[2].Purpose);
        Assert.Contains(Summary, calls[2].Prompt);
        Assert.Equal("business-decision", calls[3].Purpose);
        Assert.Equal(AgentRole.Architect, calls[4].Role);
        Assert.Contains(Summary, calls[4].Prompt);
        Assert.Contains(state.Business.Research!.Context, calls[4].Prompt);
        var saved = Json.Parse<ImportAnalysis>(File.ReadAllText(Path.Combine(root, ".factory/import-analysis.json")));
        Assert.Equal(Summary, saved.Summary);
        Assert.Equal("web/cart.ts", Assert.Single(saved.Evidence));
        Assert.Contains(calls, request => request.Role == AgentRole.Qa);
        Assert.Contains("export const cart = [];", File.ReadAllText(Path.Combine(root, "web/cart.ts")));
        Assert.Contains("export const total = 0;", File.ReadAllText(Path.Combine(root, "web/cart.ts")));
        Assert.NotEqual(original, SprintReports.SourceFingerprint(root));
        Assert.Single(fixture.Commands.Calls, command => command.Arguments.Contains("--all-projects"));
        Assert.Single(fixture.Commands.Calls, command => command.Arguments.Any(arg => arg.StartsWith("--sarif-file-output=")));
        Assert.Equal("noProjects", state.CodeQuality!.SnykStatus);
        Assert.Equal(WorkStatus.Done, state.Deployment.Status);
        Assert.NotEmpty(state.Deployment.Plan!.Services);
        Assert.NotEmpty(state.Deployment.Plan.StageServices);
    }

    [Theory]
    [InlineData("missing.ts")]
    [InlineData(".factory/import.json")]
    [InlineData("goal.md")]
    [InlineData("docs/goal.md")]
    public async Task InvalidEvidenceStopsBeforeRequirementsOrExecution(string evidence)
    {
        using var fixture = Imported(evidence);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Orchestrator.StartAsync("proj1", true));
        Assert.Single(fixture.Agents.Calls);
        Assert.Empty(fixture.Commands.Calls);
        var state = fixture.Store.Load("proj1");
        Assert.Equal(WorkStatus.Failed, state.Business.Status);
        Assert.Null(state.Plan);
        Assert.Null(state.Business.Import);
    }

    [Fact]
    public async Task OnlyHostInventoryExtendsOwnershipAndPlanOnlyStillRequiresBusinessAnalysis()
    {
        using var fixture = Imported();
        Assert.Throws<InvalidDataException>(() => PlanValidator.Validate(fixture.Plan));
        var state = await fixture.Orchestrator.PlanAsync("proj1");
        Assert.Equal(WorkStatus.Done, state.Business.Status);
        var import = state.Business.Import;
        Assert.NotNull(import);
        foreach (var allowed in new[] { "web/new.ts", "web", "package.json", "tests/cart.ts" })
        {
            fixture.Plan.Tasks[0].OwnedPaths = [allowed];
            PlanValidator.Validate(fixture.Plan, import);
        }
        foreach (var forbidden in new[] { "unknown/file", "package.json/other", "web/../goal.md", "web/.pi/settings.json",
            "goal.md", "docs/quality/x", "docs/sprints/x", ".factory/state.json", "docs/feedback-images/x" })
        {
            fixture.Plan.Tasks[0].OwnedPaths = [forbidden];
            Assert.Throws<InvalidDataException>(() => PlanValidator.Validate(fixture.Plan, import));
        }
        var repair = SprintPlanner.AddRegressionRepair(fixture.Store.Load("proj1"), "integration failed");
        Assert.Contains("web/cart.ts", repair.OwnedPaths);
    }
}
