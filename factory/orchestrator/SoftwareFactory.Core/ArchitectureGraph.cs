namespace SoftwareFactory.Core;

internal sealed record ArchitectureNode(string Name, string File, int Line);

internal sealed class ArchitectureGraph(string kind)
{
    public string Kind { get; } = kind;
    public string Status { get; set; } = "complete";
    public Dictionary<string, ArchitectureNode> Nodes { get; } = new(StringComparer.Ordinal);
    public HashSet<(string From, string To)> Edges { get; } = [];
    public int Unresolved { get; set; }
    public List<string> Limitations { get; } = [];

    public static ArchitectureGraph FromCSharp(CodeQualityReport report)
    {
        var graph = new ArchitectureGraph("csharp");
        // Partial classes and multiple target frameworks may produce several declarations
        // of a single type. The same qualified name in another project is a different type.
        static string Key(string project, string name) => project + "\0" + name;
        foreach (var type in report.Classes.OrderBy(c => c.File, StringComparer.Ordinal).ThenBy(c => c.Line))
            graph.Nodes.TryAdd(Key(type.Project, type.Name), new(type.Name, type.File, type.Line));
        foreach (var edge in report.Dependencies)
        {
            var from = Key(edge.FromProject, edge.From);
            var to = Key(edge.ToProject, edge.To);
            if (from != to) graph.Edges.Add((from, to));
        }

        if (report.CSharpStatus == "partial")
            graph.Limitations.Add("Roslyn nie ukończył analizy wszystkich projektów C#. Część zależności może być niewidoczna.");
        if (report.CompilerErrors > 0)
            graph.Limitations.Add("Błędy kompilacji mogą utrudniać rozpoznanie zależności między klasami.");
        if (graph.Limitations.Count != 0) graph.Status = "partial";
        else if (graph.Nodes.Count == 0) graph.Status = "notApplicable";
        return graph;
    }

    public ArchitectureAnalysis Analyze(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var keys = Nodes.Keys.Order(StringComparer.Ordinal).ToArray();
        var ids = keys.Index().ToDictionary(item => item.Item, item => item.Index, StringComparer.Ordinal);
        var outgoing = keys.Select(_ => new List<int>()).ToArray();
        var incoming = keys.Select(_ => new List<int>()).ToArray();
        var missing = 0;
        foreach (var (from, to) in Edges)
        {
            ct.ThrowIfCancellationRequested();
            if (from == to) continue;
            if (!ids.TryGetValue(from, out var source) || !ids.TryGetValue(to, out var target))
            {
                missing++;
                continue;
            }
            outgoing[source].Add(target);
            incoming[target].Add(source);
        }

        var groups = CyclicGroups(outgoing, incoming, ct);
        var cycles = groups.OrderByDescending(g => g.Count).ThenBy(g => g[0]).Take(5)
            .Select(g => new ArchitectureCycle(g.Count, g.Take(5).Select(Location).ToArray())).ToArray();
        var topOut = Top(outgoing);
        var topIn = Top(incoming);
        var metrics = new ArchitectureMetrics(keys.Length, outgoing.Sum(edges => edges.Count), groups.Count, groups.Sum(g => g.Count),
            outgoing.Count(edges => edges.Count >= ArchitectureMetrics.FanOutThreshold),
            topOut.FirstOrDefault()?.FanOut ?? 0, topIn.FirstOrDefault()?.FanIn ?? 0);
        var limitations = new List<string>(Limitations);
        if (missing > 0) limitations.Add("Pominięto zależności do elementów spoza rozpoznanego grafu.");
        return new(Kind, missing + Unresolved > 0 ? "partial" : Status, metrics, Unresolved + missing, limitations, cycles, topOut, topIn);

        ArchitectureLocation[] Top(List<int>[] links) => Enumerable.Range(0, keys.Length)
            .Where(i => links[i].Count != 0).OrderByDescending(i => links[i].Count).ThenBy(i => i)
            .Take(5).Select(Location).ToArray();

        ArchitectureLocation Location(int id)
        {
            var node = Nodes[keys[id]];
            return new(Clip(node.Name), Clip(node.File), node.Line, incoming[id].Count, outgoing[id].Count);
        }
    }

    // Iterative Kosaraju. Each strongly connected component of size > 1 is one
    // cyclic group, regardless of how many paths close a loop inside the group.
    private static List<List<int>> CyclicGroups(List<int>[] outgoing, List<int>[] incoming, CancellationToken ct)
    {
        var seen = new bool[outgoing.Length];
        var stack = new Stack<(int Node, int Next)>();
        var order = new List<int>(outgoing.Length);
        for (var i = 0; i < outgoing.Length; i++)
            if (!seen[i]) Visit(i, outgoing, order);

        Array.Clear(seen);
        var groups = new List<List<int>>();
        var members = new List<int>();
        for (var i = order.Count - 1; i >= 0; i--)
        {
            if (seen[order[i]]) continue;
            members.Clear();
            Visit(order[i], incoming, members);
            if (members.Count < 2) continue;
            members.Sort(); // Stable examples, not a purported path through the group.
            groups.Add(members);
            members = [];
        }
        return groups;

        void Visit(int start, List<int>[] links, List<int> finished)
        {
            seen[start] = true;
            stack.Push((start, 0));
            while (stack.TryPop(out var frame))
            {
                ct.ThrowIfCancellationRequested();
                var (node, next) = frame;
                if (next == links[node].Count)
                {
                    finished.Add(node);
                    continue;
                }
                stack.Push((node, next + 1));
                var child = links[node][next];
                if (seen[child]) continue;
                seen[child] = true;
                stack.Push((child, 0));
            }
        }
    }

    private static string Clip(string value) => value.Length <= 240 ? value :
        value[..(char.IsHighSurrogate(value[238]) ? 238 : 239)] + "…";
}
