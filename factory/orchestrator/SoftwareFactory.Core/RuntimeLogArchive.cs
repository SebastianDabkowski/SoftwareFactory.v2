using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

public static partial class RuntimeLogArchive
{
    public static string PathFor(FactoryStore store, string project, string session) =>
        FactoryStore.SafePath(RuntimeControl.DirectoryPath(store, project, session), "logs.jsonl");

    public static RuntimeLogLine Line(string service, string stream, string text) =>
        new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, service, stream,
            text.Length > 16000 ? text[..16000] : text, IsSuspicious(text));

    public static bool IsSuspicious(string text)
    {
        text = Ansi().Replace(text, "");
        return ErrorSignal().IsMatch(text);
    }

    public static async Task AppendAsync(FactoryStore store, string project, string session, RuntimeLogLine line)
    {
        var path = PathFor(store, project, session);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        await File.AppendAllTextAsync(path, JsonSerializer.Serialize(line, Json.OptionsWithoutIndent) + "\n");
    }

    public static List<RuntimeLogLine> Recent(FactoryStore store, string project, string session, int count = 200)
    {
        var path = PathFor(store, project, session);
        if (!File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var offset = Math.Max(0, stream.Length - 512 * 1024);
        stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (offset > 0) _ = reader.ReadLine();
        var result = new Queue<RuntimeLogLine>();
        while (reader.ReadLine() is { } text)
        {
            try { result.Enqueue(Json.Parse<RuntimeLogLine>(text)); }
            catch (JsonException) { continue; } // tolerate a concurrent final partial line, never consume it as evidence
            if (result.Count > count) result.Dequeue();
        }
        return result.ToList();
    }

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    private static partial Regex Ansi();
    [GeneratedRegex(@"(^|\]\s*|\s)(fail|error|critical|fatal|warn|warning)\s*[:\[]|unhandled\s+(exception|rejection)|uncaught\s|\b[A-Za-z][A-Za-z0-9.]*Exception\b|npm ERR!|internal server error|Request finished.*\s5\d\d\s|HTTP/\S+\s5\d\d\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorSignal();
}
