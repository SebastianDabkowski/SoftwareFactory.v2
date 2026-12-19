using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public sealed record TaskChurn(int Added, int Deleted, int Files);
public sealed record FileActivity(string File, int Changes, int? Complexity, long? Hotspot);
public sealed record ChangePair(string First, string Second, int SharedTasks, double Coupling);
public sealed record EvolutionAnalysis(string Status, int Tasks, int ChurnTasks, long? Added, long? Deleted,
    double? ChangeImpact, double? ReworkRate, double? DefectDensity, IReadOnlyList<FileActivity> Files,
    IReadOnlyList<ChangePair> TemporalCoupling, IReadOnlyList<string> Limitations);

internal static class ArchitectureEvolution
{
    private const int TaskWindow = 100;
    private const int MiB = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] ExcludedSuffixes =
        [".d", ".min", ".generated", ".designer", ".g", ".g.i", ".bundle"];

    // Read under the integration gate while both the approved candidate and original still exist.
    // The host persists only the aggregate, in the same save as the accepted task's file list.
    internal static TaskChurn? Capture(string root, string candidate, IReadOnlyList<FileChange> changes, CancellationToken ct)
    {
        var bytes = 8 * MiB;
        var comparisons = 4_000_000;
        int files = 0, added = 0, deleted = 0;
        try
        {
            foreach (var change in changes)
            {
                ct.ThrowIfCancellationRequested();
                if (!Source(change.Path)) continue;
                if (++files > 128) return null;
                var before = change.OriginalHash is null ? [] :
                    Lines(Read(root, change.Path, ref bytes, change.OriginalHash));
                var after = change.NewHash is null ? [] :
                    Lines(Read(candidate, change.Path, ref bytes, change.NewHash));
                var common = CommonLines(before, after, ref comparisons, ct);
                added += after.Length - common;
                deleted += before.Length - common;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // Missing history is preferable to a guessed count or a failed integration.
            return null;
        }
        return files == 0 ? null : new(added, deleted, files);
    }

    private static string Read(string root, string relative, ref int remaining, string? hash = null)
    {
        using var stream = File.OpenRead(FactoryStore.SafePath(root, relative));
        var size = stream.Length;
        if (size > MiB || size > remaining) throw new InvalidDataException("Evolution source budget exceeded.");
        remaining -= (int)size;
        var data = new byte[(int)size];
        stream.ReadExactly(data);
        if (data.AsSpan().Contains((byte)0) || hash != null && Convert.ToHexString(SHA256.HashData(data)) != hash)
            throw new InvalidDataException("Not the expected text file.");
        return Utf8.GetString(data).TrimStart('\uFEFF');
    }

    private static string[] Lines(string text)
    {
        if (text.Length == 0) return [];
        var normalized = text.ReplaceLineEndings("\n");
        if (normalized.EndsWith('\n')) normalized = normalized[..^1];
        if (normalized.AsSpan().Count('\n') >= 50_000) throw new InvalidDataException("Evolution line budget exceeded.");
        return normalized.Split('\n');
    }

    // Exact insertion/deletion counts via the longest common subsequence. Trim identical
    // prefixes and suffixes first. Reject an expensive middle rather than approximating it.
    private static int CommonLines(string[] left, string[] right, ref int budget, CancellationToken ct)
    {
        int start = 0, end = 0;
        var length = Math.Min(left.Length, right.Length);
        while (start < length && left[start] == right[start]) start++;
        while (start + end < length && left[^(end + 1)] == right[^(end + 1)]) end++;
        var n = left.Length - start - end;
        var m = right.Length - start - end;
        if (n == 0 || m == 0) return start + end;
        if ((long)n * m > budget) throw new InvalidDataException("Evolution diff budget exceeded.");
        budget -= n * m;
        var row = new int[m + 1];
        for (var i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var diagonal = 0;
            for (var j = 1; j <= m; j++)
            {
                var old = row[j];
                row[j] = left[start + i] == right[start + j - 1] ? diagonal + 1 : Math.Max(old, row[j - 1]);
                diagonal = old;
            }
        }
        return start + end + row[m];
    }

    internal static EvolutionAnalysis Measure(string root, ProjectState state, CodeQualityReport report,
        IReadOnlyList<ModuleBoundary> boundaries, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var notes = new List<string>();
        var changes = new Dictionary<string, int>(StringComparer.Ordinal);
        var modules = new Dictionary<string, int>(StringComparer.Ordinal);
        var pairs = new Dictionary<(string First, string Second), int>();
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        var repairs = new HashSet<string>(StringComparer.Ordinal);
        int churnTasks = 0, touched = 0, remaining = 20_000;
        long added = 0, deleted = 0;
        var mappingComplete = true;
        foreach (var task in AcceptedTasks(state))
        {
            ct.ThrowIfCancellationRequested();
            if (accepted.Count == TaskWindow) break;
            var files = task.Execution.ChangedFiles;
            if (files.Count > remaining)
            {
                notes.Add("Przekroczono limit 20 000 ścieżek w historii zmian. Pokazano tylko nowsze zadania.");
                break;
            }
            remaining -= files.Count;
            var source = files.Where(Source).Distinct(StringComparer.Ordinal).ToArray();
            if (source.Length == 0) continue;
            accepted.Add(task.Id);
            if (task.Repair) repairs.Add(task.Id);
            if (task.Execution.Churn is { Added: >= 0, Deleted: >= 0 } churn && churn.Files == source.Length)
            {
                churnTasks++;
                added += churn.Added;
                deleted += churn.Deleted;
            }

            var changed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in source)
            {
                ct.ThrowIfCancellationRequested();
                changes[file] = changes.GetValueOrDefault(file) + 1;
                if (ModuleAnalyzer.Resolve(file, boundaries) is { } module) changed.Add(module);
                else mappingComplete = false;
            }
            // One task contributes at most once to each module and each unordered pair.
            if (changed.Count > 64) mappingComplete = false;
            if (!mappingComplete) continue;
            touched += changed.Count;
            var names = changed.Order(StringComparer.Ordinal).ToArray();
            for (var i = 0; i < names.Length; i++)
            {
                modules[names[i]] = modules.GetValueOrDefault(names[i]) + 1;
                for (var j = 0; j < i; j++)
                {
                    var pair = (names[j], names[i]);
                    pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
                }
            }
        }
        if (accepted.Count == 0)
            return new(notes.Count == 0 ? "notApplicable" : "partial", 0, 0, null, null, null, null, null, [], [],
                [.. notes, "Brak zaakceptowanych zadań ze zmianami kodu C# lub JS/TS w src."]);

        if (churnTasks < accepted.Count)
            notes.Add($"Pełny pomiar dodanych i usuniętych linii obejmuje {churnTasks} z {accepted.Count} zadań. Brakuje danych historycznych lub porównanie przekroczyło limit.");
        if (!mappingComplete)
            notes.Add("Nie udało się przypisać wszystkich zmian do modułów lub zadanie przekroczyło 64 moduły. Pominięto współzmienność i zasięg zmian.");
        var coupling = !mappingComplete ? [] : pairs.Where(p => p.Value >= 2).Select(p => new ChangePair(
                p.Key.First, p.Key.Second, p.Value, (double)p.Value / (modules[p.Key.First] + modules[p.Key.Second] - p.Value)))
            .OrderByDescending(p => p.Coupling).ThenByDescending(p => p.SharedTasks)
            .ThenBy(p => p.First, StringComparer.Ordinal).ThenBy(p => p.Second, StringComparer.Ordinal).Take(10).ToArray();

        // A retry can be due to infrastructure. Count only explicit repair tasks and actual
        // linked tickets. Merged tickets and repeated reports do not inflate defect density.
        var bugs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bug in state.Bugs.Where(b => b.MergedIntoBugId == null))
        {
            var linked = false;
            if (accepted.Contains(bug.TaskId)) { repairs.Add(bug.TaskId); linked = true; }
            if (bug.SourceRepairTaskId is { } repair && accepted.Contains(repair)) { repairs.Add(repair); linked = true; }
            if (linked) bugs.Add(bug.Id);
        }
        var lines = CurrentLines(root, ct);
        if (lines == null) notes.Add("Brak pełnej liczby niepustych linii bieżącego kodu. Nie wyliczono gęstości zgłoszeń.");
        var filesByActivity = Activities(changes, report);
        return new(notes.Count == 0 ? "complete" : "partial", accepted.Count, churnTasks,
            churnTasks == 0 ? null : added, churnTasks == 0 ? null : deleted,
            mappingComplete ? (double)touched / accepted.Count : null, (double)repairs.Count / accepted.Count,
            bugs.Count * 1000d / lines, filesByActivity, coupling, notes);
    }

    private sealed record Acceptance(string Id, DateTimeOffset At, TaskExecution Execution, bool Repair);

    private static IEnumerable<Acceptance> AcceptedTasks(ProjectState state)
    {
        // Sprint snapshots can repeat tasks on retries. Prefer the current host-owned
        // execution when it is marked done. Older snapshots also cover retired tasks.
        var current = (state.Plan?.Tasks ?? []).Concat(state.RetiredTasks.Select(r => r.Task))
            .Where(t => t.Status == WorkStatus.Done)
            .Select(t => new Acceptance(t.Id, t.EndTask ?? DateTimeOffset.MinValue, t.Execution, t.IsRepair));
        var history = state.Sprints.OrderByDescending(s => s.Number).SelectMany(s =>
            (s.Report?.Tasks ?? []).Where(t => t.Status == WorkStatus.Done)
                .Select(t => new Acceptance(t.Id, s.FinishedAt ?? s.StartedAt, t.Execution, false)));
        return current.Concat(history).DistinctBy(t => t.Id).OrderByDescending(t => t.At).ThenBy(t => t.Id, StringComparer.Ordinal);
    }

    private static FileActivity[] Activities(Dictionary<string, int> changes, CodeQualityReport report)
    {
        var complexity = new Dictionary<string, int>(StringComparer.Ordinal);
        if (report.CSharpStatus == "complete")
            foreach (var method in report.Methods.Where(m => changes.ContainsKey(m.File)))
                complexity[method.File] = Math.Max(method.Complexity, complexity.GetValueOrDefault(method.File));
        var activity = changes.Select(c =>
        {
            int? max = complexity.TryGetValue(c.Key, out var value) ? value : null;
            return new FileActivity(c.Key, c.Value, max, (long?)max * c.Value);
        }).ToArray();
        return activity.OrderByDescending(a => a.Changes).ThenBy(a => a.File, StringComparer.Ordinal).Take(10)
            .Concat(activity.Where(a => a.Hotspot != null).OrderByDescending(a => a.Hotspot)
                .ThenBy(a => a.File, StringComparer.Ordinal).Take(10)).DistinctBy(a => a.File).ToArray();
    }

    private static bool Excluded(string part) => part.StartsWith('.') || part.ToLowerInvariant() is
        "node_modules" or "bin" or "obj" or "dist" or "out" or "build" or "coverage" or "vendor" or "generated"
        or "__generated__" or "test-results" or "tests" or "test" or "__tests__"
        || part.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase);

    private static bool Source(string file)
    {
        if (string.IsNullOrEmpty(file) || !file.StartsWith("src/", StringComparison.Ordinal) || !PlanValidator.IsImportSource(file)
            || file.Split('/').Any(Excluded) || ModuleAnalyzer.IsTest(file)) return false;
        if (Path.GetExtension(file).ToLowerInvariant() is not (".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".mts" or ".mjs" or ".cts" or ".cjs")) return false;
        var stem = Path.GetFileNameWithoutExtension(file);
        return !ExcludedSuffixes.Any(ext => stem.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    // Bound the denominator scan and refuse to divide by a partial line count.
    private static int? CurrentLines(string root, CancellationToken ct)
    {
        try
        {
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new(FactoryStore.SafePath(root, "src")));
            int remaining = 32 * MiB, entries = 50_000, files = 4096, lines = 0;
            while (pending.TryPop(out var dir))
            {
                foreach (var item in dir.EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (--entries < 0) return null;
                    if (Excluded(item.Name) || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (item is DirectoryInfo sub) { pending.Push(sub); continue; }
                    var path = Path.GetRelativePath(root, item.FullName).Replace('\\', '/');
                    if (!Source(path)) continue;
                    if (--files < 0) return null;
                    using var reader = new StringReader(Read(root, path, ref remaining));
                    while (reader.ReadLine() is { } line)
                        if (!string.IsNullOrWhiteSpace(line)) lines++;
                }
            }
            return lines == 0 ? null : lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { return null; }
    }
}
