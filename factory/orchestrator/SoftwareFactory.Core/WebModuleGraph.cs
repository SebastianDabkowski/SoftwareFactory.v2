using System.Text;

namespace SoftwareFactory.Core;

/// <summary>Static relative ESM imports and re-exports in src. No execution of the project's
/// tooling, resolution of package/tsconfig aliases, CommonJS or dynamic imports.</summary>
internal static class WebModuleGraph
{
    private static readonly string[] Extensions = [".ts", ".tsx", ".js", ".jsx", ".mts", ".mjs", ".cts", ".cjs"];
    private static readonly string[] GeneratedSuffixes = [".d", ".min", ".generated", ".g", ".bundle"];
    private const int MaxFiles = 4096;
    private const int MaxFileBytes = 1024 * 1024;

    public static ArchitectureGraph Read(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var graph = new ArchitectureGraph("web");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            var source = new DirectoryInfo(FactoryStore.SafePath(root, "src"));
            if (source.Exists) Discover(source);
            var remainingBytes = 32 * MaxFileBytes;
            var remainingImports = 100_000;
            foreach (var file in graph.Nodes.Keys.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = File.OpenRead(FactoryStore.SafePath(root, file));
                    var size = stream.Length;
                    if (size > MaxFileBytes || size > remainingBytes)
                    {
                        Partial("Pominięto moduły przekraczające limit 1 MiB na plik lub 32 MiB łącznie.");
                        continue;
                    }
                    var bytes = new byte[(int)size];
                    remainingBytes -= bytes.Length;
                    stream.ReadExactly(bytes);
                    foreach (var path in Imports(Encoding.UTF8.GetString(bytes)))
                    {
                        token.ThrowIfCancellationRequested();
                        if (--remainingImports < 0) break;
                        if (!(path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal)
                            || path is "." or "..")) continue;
                        var specifier = path.Split(['?', '#'], 2)[0];
                        if (Path.GetExtension(specifier).ToLowerInvariant() is ".css" or ".scss" or ".sass" or ".less"
                            or ".json" or ".svg" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".woff" or ".woff2") continue;
                        var target = Resolve(graph, file, specifier);
                        if (target is null) graph.Unresolved++;
                        else if (file != target) graph.Edges.Add((file, target));
                    }
                    if (remainingImports < 0)
                    {
                        Partial("Przekroczono limit 100 000 importów JS/TS.");
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Partial("Nie udało się odczytać części modułów JS/TS.");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Partial("Przekroczono limit czasu analizy modułów JS/TS.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Partial("Nie udało się odczytać wszystkich katalogów źródłowych JS/TS.");
        }
        if (graph.Unresolved > 0) Partial($"Nie rozwiązano {graph.Unresolved} względnych importów JS/TS.");
        if (graph.Nodes.Count == 0 && graph.Status == "complete") graph.Status = "notApplicable";
        return graph;

        void Partial(string message)
        {
            graph.Status = "partial";
            if (!graph.Limitations.Contains(message)) graph.Limitations.Add(message);
        }

        void Discover(DirectoryInfo start)
        {
            var pending = new Stack<DirectoryInfo>();
            pending.Push(start);
            var remaining = 50_000;
            while (pending.TryPop(out var directory))
            {
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (--remaining < 0 || graph.Nodes.Count >= MaxFiles)
                    {
                        Partial("Ograniczono analizę JS/TS do 4096 modułów i 50 000 wpisów katalogowych.");
                        return;
                    }
                    if (item.Name.StartsWith('.') || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    var name = item.Name.ToLowerInvariant();
                    if (item is DirectoryInfo sub)
                    {
                        if (name is not ("node_modules" or "bin" or "obj" or "dist" or "out" or "build" or "coverage"
                            or "vendor" or "generated" or "__generated__" or "test-results")) pending.Push(sub);
                        continue;
                    }
                    if (!Extensions.Contains(Path.GetExtension(name))) continue;
                    var stem = Path.GetFileNameWithoutExtension(name);
                    if (GeneratedSuffixes.Any(s => stem.EndsWith(s, StringComparison.Ordinal))) continue;
                    var key = Path.GetRelativePath(root, item.FullName).Replace('\\', '/');
                    graph.Nodes[key] = new(key, key, 1);
                }
            }
        }
    }

    // Resolve only against the set of regular files already discovered, never against
    // arbitrary filesystem paths supplied by the code. Match emitted ESM paths to TS sources.
    private static string? Resolve(ArchitectureGraph graph, string importer, string specifier)
    {
        var segments = importer.Split('/').ToList();
        segments.RemoveAt(segments.Count - 1);
        foreach (var part in specifier.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (segments.Count <= 1) return null;
                segments.RemoveAt(segments.Count - 1);
            }
            else segments.Add(part);
        }
        var path = string.Join('/', segments);
        if (graph.Nodes.ContainsKey(path)) return path;
        string[] replacements = Path.GetExtension(path) switch
        {
            ".js" => [".ts", ".tsx"], ".jsx" => [".tsx"], ".mjs" => [".mts"], ".cjs" => [".cts"], _ => []
        };
        foreach (var extension in replacements)
            if (Path.ChangeExtension(path, extension) is { } candidate && graph.Nodes.ContainsKey(candidate)) return candidate;
        foreach (var prefix in new[] { path, path + "/index" })
            foreach (var extension in Extensions)
                if (graph.Nodes.ContainsKey(prefix + extension)) return prefix + extension;
        return null;
    }

    // A small lexical pass over declarations, including multiline clauses. Skip comments,
    // strings and template literals rather than matching import-like text inside them.
    private static IEnumerable<string> Imports(string text)
    {
        var start = true;
        var clause = false;
        var expectPath = false;
        for (var i = 0; i < text.Length;)
        {
            var ch = text[i++];
            if (ch is '\n' or '\r') { start = true; continue; }
            if (char.IsWhiteSpace(ch) || ch == '\uFEFF') continue;
            if (ch == '/' && i < text.Length && text[i] == '/')
            {
                while (i < text.Length && text[i] is not ('\n' or '\r')) i++;
                continue;
            }
            if (ch == '/' && i < text.Length && text[i] == '*')
            {
                var end = text.IndexOf("*/", i + 1, StringComparison.Ordinal);
                if (end < 0) yield break;
                i = end + 2;
                continue;
            }
            if (ch is '\'' or '"' or '`')
            {
                var begin = i;
                while (i < text.Length && text[i] != ch)
                {
                    if (text[i] == '\\') i++;
                    i++;
                }
                if (i >= text.Length) yield break;
                if (expectPath && ch != '`') yield return text[begin..i];
                i++;
                clause = expectPath = start = false;
                continue;
            }
            if (char.IsLetter(ch) || ch is '$' or '_')
            {
                var begin = i - 1;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '$' or '_')) i++;
                var word = text.AsSpan(begin, i - begin);
                if (start && word is "import" or "export")
                {
                    clause = true;
                    expectPath = word is "import";
                }
                else expectPath = clause && word is "from";
            }
            else
            {
                if (ch is not ('{' or '}' or ',' or '*')) clause = false;
                expectPath = false;
            }
            start = ch == ';';
        }
    }
}
