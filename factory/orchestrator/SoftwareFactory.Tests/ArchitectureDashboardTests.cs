using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ArchitectureDashboardTests
{
    [Fact]
    public async Task RealQualityRefreshMeasuresRelativeImportsAndKeepsCandidatesAndPartialResultsOutOfTrend()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var options = new FactoryOptions { CodeQuality = new() { Enabled = true, AgentEnabled = false } };
        var service = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        var path = FactoryStore.SafePath(root, ArchitectureDashboard.SnapshotPath);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/app.ts"), "import './price';");
        var price = FactoryStore.SafePath(root, "src/price.ts");
        FactoryStore.AtomicWrite(price, "export * from './app';");

        var candidate = await new CodeQualityEngine(options, f.Commands).AnalyzeAsync(root, [], false);
        Assert.Equal(1, candidate.Architecture.Single(a => a.Kind == "web").Metrics.CyclicGroups);
        Assert.False(File.Exists(path));

        var first = await service.ReportCodeQualityAsync("proj1", true);
        var firstReference = f.Store.Load("proj1").CodeQuality;
        var dashboard = Assert.IsType<ArchitectureDashboard>(ArchitectureDashboard.Read(root, firstReference));
        var point = Assert.Single(dashboard.History);
        Assert.Equal(("web", first.At, 2), (point.Kind, point.At, point.Metrics.CyclicNodes));
        Assert.Equal("notApplicable", dashboard.Analyses.Single(a => a.Kind == "csharp").Status);
        Assert.Empty(first.GateErrors);
        var markdown = File.ReadAllText(FactoryStore.SafePath(root, CodeQualityEngine.ReportPath));
        Assert.Contains("Grupy cykliczne: 1", markdown);
        Assert.Contains("Efferent Coupling (Ce, fan-out)", markdown);
        Assert.Contains("Afferent Coupling (Ca, fan-in)", markdown);
        Assert.Contains("src/price.ts", markdown);
        using var json = JsonDocument.Parse(File.ReadAllText(FactoryStore.SafePath(root, CodeQualityEngine.JsonPath)));
        Assert.Equal(2, json.RootElement.GetProperty("architecture").GetArrayLength());

        FactoryStore.AtomicWrite(price, "import './missing';");
        await service.ReportCodeQualityAsync("proj1", true);
        Assert.Null(ArchitectureDashboard.Read(root, firstReference));
        var partial = Assert.IsType<ArchitectureDashboard>(ArchitectureDashboard.Read(root, f.Store.Load("proj1").CodeQuality));
        Assert.Equal("partial", partial.Analyses.Single(a => a.Kind == "web").Status);
        Assert.Equal(point, Assert.Single(partial.History));

        FactoryStore.AtomicWrite(price, "export const total = 1;");
        await service.ReportCodeQualityAsync("proj1", true);
        var latest = Assert.IsType<ArchitectureDashboard>(ArchitectureDashboard.Read(root, f.Store.Load("proj1").CodeQuality));
        Assert.Equal([2, 0], latest.History.Select(s => s.Metrics.CyclicNodes));
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public void HistoryIsBoundedPerLanguageAndRepeatedPublicationIsIdempotent()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var state = f.Store.Load("proj1");
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i < 32; i++)
        {
            var report = new CodeQualityReport { At = start.AddDays(i), Architecture =
                [Graph("csharp", i + 1), Graph("web", i + 2)] };
            CodeQualityEngine.Publish(root, state, report);
            if (i == 31) CodeQualityEngine.Publish(root, state, report);
        }
        var snapshot = Assert.IsType<ArchitectureDashboard>(ArchitectureDashboard.Read(root, state.CodeQuality));
        Assert.False(snapshot.HistoryPartial);
        Assert.Equal(60, snapshot.History.Count);
        Assert.Equal(Enumerable.Range(3, 30), snapshot.History.Where(s => s.Kind == "csharp").Select(s => s.Metrics.Nodes));
        Assert.Equal(Enumerable.Range(4, 30), snapshot.History.Where(s => s.Kind == "web").Select(s => s.Metrics.Nodes));

        static ArchitectureAnalysis Graph(string kind, int count) =>
            new(kind, "complete", new(count, 0, 0, 0, 0, 0, 0), 0, [], [], [], []);
    }

    [Fact]
    public void LegacyAndCorruptSnapshotsDoNotHideTheQualityReport()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var state = f.Store.Load("proj1");
        var report = new CodeQualityReport { Architecture = [new ArchitectureGraph("web") { Status = "notApplicable" }.Analyze()] };
        var reference = new CodeQualityReference("unused", report.At, 0, 0, []);
        Assert.Null(ArchitectureDashboard.Read(root, reference));
        var path = FactoryStore.SafePath(root, ArchitectureDashboard.SnapshotPath);
        foreach (var corrupted in new[] { "{", "{}", "{\"analyses\":[null]}", new string(' ', 512 * 1024 + 1) })
        {
            FactoryStore.AtomicWrite(path, corrupted);
            Assert.Null(ArchitectureDashboard.Read(root, reference));
        }
        CodeQualityEngine.Publish(root, state, report);
        var snapshot = Assert.IsType<ArchitectureDashboard>(ArchitectureDashboard.Read(root, state.CodeQuality));
        Assert.True(snapshot.HistoryPartial);
        Assert.Empty(snapshot.History);
        Assert.True(File.Exists(FactoryStore.SafePath(root, CodeQualityEngine.ReportPath)));
    }
}
