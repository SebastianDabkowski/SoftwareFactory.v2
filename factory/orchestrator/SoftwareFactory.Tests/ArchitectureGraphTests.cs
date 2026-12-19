using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ArchitectureGraphTests
{
    [Fact]
    public void PartialDeclarationsShareOneIdentityWithinTheirProject()
    {
        var report = new CodeQualityReport { CSharpStatus = "complete" };
        const string app = "src/App.csproj", lib = "src/Lib.csproj", type = "global::Example.Part";
        report.Classes.AddRange([
            new(app, "src/B.cs", 5, type, 10), new(app, "src/A.cs", 7, type, 20),
            new(app, "src/A.cs", 7, type, 20), new(lib, "src/Lib.cs", 2, type, 14)
        ]);
        report.Dependencies.AddRange([
            new(app, type, "src/A.cs", app, type),
            new(app, type, "src/A.cs", lib, type), new(app, type, "src/B.cs", lib, type)
        ]);

        var result = ArchitectureGraph.FromCSharp(report).Analyze();
        Assert.Equal("complete", result.Status);
        Assert.Equal(new ArchitectureMetrics(2, 1, 0, 0, 0, 1, 1), result.Metrics);
        Assert.Equal(new ArchitectureLocation(type, "src/A.cs", 7, 0, 1), Assert.Single(result.Outgoing));
        Assert.Equal("src/Lib.cs", Assert.Single(result.Incoming).File);
    }

    [Fact]
    public void OverlappingLoopsAreOneGroupAndAOneWayBridgeDoesNotMergeGroups()
    {
        var graph = new ArchitectureGraph("web");
        foreach (var name in new[] { "F", "E", "D", "C", "B", "A", "isolated" })
            graph.Nodes.Add(name, new(name, name, 1));
        graph.Edges.UnionWith([
            ("A", "B"), ("B", "A"), ("B", "C"), ("C", "B"),
            ("C", "D"), ("D", "E"), ("E", "D"), ("F", "E"),
            ("A", "B"), ("F", "F")
        ]);
        var result = graph.Analyze();
        Assert.Equal(new ArchitectureMetrics(7, 8, 2, 5, 0, 2, 2), result.Metrics);
        Assert.Collection(result.Cycles,
            group => Assert.Equal(["A", "B", "C"], group.Members.Select(member => member.Name)),
            group => Assert.Equal(["D", "E"], group.Members.Select(member => member.Name)));
        Assert.Equal("B", result.Outgoing[0].Name);
        Assert.Equal("B", result.Incoming[0].Name);
    }

    [Fact]
    public void HighFanOutIsInclusiveAndEvidenceLimitsDoNotTruncateTotals()
    {
        var graph = new ArchitectureGraph("web");
        for (var group = 0; group < 7; group++)
        {
            var center = $"center-{group}";
            graph.Nodes.Add(center, new(center, center, 1));
            for (var leaf = 0; leaf < (group == 0 ? 8 : 7); leaf++)
            {
                var name = $"leaf-{group}-{leaf}";
                graph.Nodes.Add(name, new(name, name, 1));
                graph.Edges.Add((center, name));
                graph.Edges.Add((name, center));
            }
        }

        var result = graph.Analyze();
        Assert.Equal(new ArchitectureMetrics(57, 100, 7, 57, 1, 8, 8), result.Metrics);
        Assert.Equal(5, result.Cycles.Count);
        Assert.Equal(9, result.Cycles[0].Size);
        Assert.All(result.Cycles, cycle => Assert.Equal(5, cycle.Members.Count));
        Assert.Equal(5, result.Outgoing.Count);
        Assert.Equal(5, result.Incoming.Count);
    }

    [Fact]
    public void MissingDataAndCompilerErrorsAreDistinguishedFromACleanGraph()
    {
        var report = new CodeQualityReport();
        Assert.Equal("notApplicable", ArchitectureGraph.FromCSharp(report).Analyze().Status);
        report.CSharpStatus = "partial";
        Assert.Equal("partial", ArchitectureGraph.FromCSharp(report).Analyze().Status);
        report.CSharpStatus = "complete";
        report.Classes.Add(new("p", "A.cs", 1, "A", 2));
        report.Diagnostics.Add(new("p", "A.cs", 1, "CS0103", "error", "Missing symbol"));
        var result = ArchitectureGraph.FromCSharp(report).Analyze();
        Assert.Equal("partial", result.Status);
        Assert.NotEmpty(result.Limitations);

        report.Diagnostics.Clear();
        report.Dependencies.Add(new("p", "A", "A.cs", "p", "missing"));
        result = ArchitectureGraph.FromCSharp(report).Analyze();
        Assert.Equal("partial", result.Status);
        Assert.Equal(1, result.Unresolved);
        Assert.Equal(new ArchitectureMetrics(1, 0, 0, 0, 0, 0, 0), result.Metrics);
    }

    [Fact]
    public void LongChainsAndCyclesDoNotRequireRecursion()
    {
        const int length = 20_000;
        var graph = new ArchitectureGraph("web");
        for (var i = 0; i < length; i++)
        {
            var name = $"file-{i}";
            graph.Nodes.Add(name, new(name, name, 1));
            if (i > 0) graph.Edges.Add(($"file-{i - 1}", name));
        }
        Assert.Empty(graph.Analyze().Cycles);
        graph.Edges.Add(($"file-{length - 1}", "file-0"));
        Assert.Equal(length, Assert.Single(graph.Analyze().Cycles).Size);
        Assert.Throws<OperationCanceledException>(() => graph.Analyze(new CancellationToken(canceled: true)));
    }
}
