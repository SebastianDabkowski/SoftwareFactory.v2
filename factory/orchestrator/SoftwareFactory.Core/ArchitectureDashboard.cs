using System.Text.Json;

namespace SoftwareFactory.Core;

public sealed record ArchitectureMetrics(int Nodes, int Edges, int CyclicGroups, int CyclicNodes, int HighFanOut, int MaxFanOut, int MaxFanIn)
{
    public const int FanOutThreshold = 8;
}

public sealed record ArchitectureLocation(string Name, string File, int Line, int FanIn, int FanOut);
public sealed record ArchitectureCycle(int Size, IReadOnlyList<ArchitectureLocation> Members);
public sealed record ArchitectureAnalysis(string Kind, string Status, ArchitectureMetrics Metrics, int Unresolved,
    IReadOnlyList<string> Limitations, IReadOnlyList<ArchitectureCycle> Cycles,
    IReadOnlyList<ArchitectureLocation> Outgoing, IReadOnlyList<ArchitectureLocation> Incoming);
public sealed record ArchitectureSample(DateTimeOffset At, string Kind, ArchitectureMetrics Metrics);

/// <summary>One bounded snapshot per project. Only publication under the project lock advances the timeline.</summary>
public sealed record ArchitectureDashboard(DateTimeOffset At, int FanOutThreshold, IReadOnlyList<ArchitectureAnalysis> Analyses,
    IReadOnlyList<ArchitectureSample> History, bool HistoryPartial)
{
    public const string SnapshotPath = ".factory/history/architecture.json";
    private const int HistoryLimit = 30;

    internal static IReadOnlyList<ArchitectureAnalysis> Measure(string root, CodeQualityReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var csharp = ArchitectureGraph.FromCSharp(report).Analyze(ct);
        report.WebGraph = WebModuleGraph.Read(root, ct);
        var web = report.WebGraph.Analyze(ct);
        return [csharp, web];
    }

    internal static void Publish(string root, CodeQualityReport report)
    {
        var path = FactoryStore.SafePath(root, SnapshotPath);
        var previous = ReadSnapshot(path, out var damaged);
        // Keep per-language histories independent. Incomplete scans never become
        // zeroes, nor does the disappearance of a language erase its old samples.
        var samples = (previous?.History ?? [])
            .Where(s => s.At < report.At)
            .Concat(report.Architecture.Where(a => a.Status == "complete" && a.Metrics.Nodes > 0)
                .Select(a => new ArchitectureSample(report.At, a.Kind, a.Metrics)))
            .GroupBy(s => s.Kind).SelectMany(g => g.OrderBy(s => s.At).TakeLast(HistoryLimit))
            .OrderBy(s => s.At).ThenBy(s => s.Kind, StringComparer.Ordinal).ToArray();
        var snapshot = new ArchitectureDashboard(report.At, ArchitectureMetrics.FanOutThreshold,
            report.Architecture, samples, damaged || previous?.HistoryPartial == true);
        FactoryStore.AtomicWrite(path, Json.Serialize(snapshot));
    }

    public static ArchitectureDashboard? Read(string root, CodeQualityReference? reference)
    {
        if (reference is null) return null;
        try
        {
            var dashboard = ReadSnapshot(FactoryStore.SafePath(root, SnapshotPath), out _);
            return dashboard?.At == reference.At ? dashboard : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { return null; }
    }

    private static ArchitectureDashboard? ReadSnapshot(string path, out bool damaged)
    {
        damaged = false;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is > 0 and <= 512 * 1024
                && JsonSerializer.Deserialize<ArchitectureDashboard>(stream, Json.Options) is { } data
                && data.At != default && data.FanOutThreshold == ArchitectureMetrics.FanOutThreshold
                && data.Analyses is { Count: > 0 and <= 2 } && data.Analyses.All(ValidAnalysis)
                && data.Analyses.DistinctBy(a => a.Kind).Count() == data.Analyses.Count
                && data.History is { Count: <= 2 * HistoryLimit }
                && data.History.All(s => s is { Kind: "csharp" or "web" } && s.At != default && s.At <= data.At && ValidMetrics(s.Metrics)))
                return data;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException) { }
        damaged = true;
        return null;
    }

    private static bool ValidMetrics(ArchitectureMetrics m) => m is { Nodes: >= 0, Edges: >= 0, CyclicGroups: >= 0,
        CyclicNodes: >= 0, HighFanOut: >= 0, MaxFanOut: >= 0, MaxFanIn: >= 0 } && m.CyclicNodes <= m.Nodes && m.HighFanOut <= m.Nodes;

    private static bool ValidLocations(IReadOnlyList<ArchitectureLocation> items) => items is { Count: <= 5 }
        && items.All(i => i is { Name.Length: > 0, File.Length: > 0, Line: > 0, FanIn: >= 0, FanOut: >= 0 });

    private static bool ValidAnalysis(ArchitectureAnalysis analysis) =>
        analysis is { Kind: "csharp" or "web", Status: "complete" or "partial" or "notApplicable", Unresolved: >= 0,
            Limitations: not null, Cycles.Count: <= 5 }
        && ValidMetrics(analysis.Metrics) && ValidLocations(analysis.Outgoing) && ValidLocations(analysis.Incoming)
        && analysis.Cycles.All(c => c is { Size: >= 2 } && ValidLocations(c.Members));
}
