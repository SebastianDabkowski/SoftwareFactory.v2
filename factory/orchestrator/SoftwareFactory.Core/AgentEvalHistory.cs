using System.Text.Json;

namespace SoftwareFactory.Core;

// Keep the panel's input independent of raw prompts, agent summaries, stdout and provider exceptions.
public sealed record AgentEvalCheck(string Label, bool Passed);
public sealed record AgentEvalSample(string Id, DateTimeOffset At, string Role, string TaskId,
    string Purpose, string Outcome, AgentEvalCheck[] Checks, string? Model = null);

public static class AgentEvalHistory
{
    public const string FileName = "agent-evals.jsonl";

    public static async Task SaveTestsAsync(FactoryStore store, bool live,
        IEnumerable<AgentEvalSample> samples, CancellationToken ct)
    {
        var path = FactoryStore.SafePath(store.Root, live ? "evals/results/live.jsonl" : "evals/results/test.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var batch = string.Concat(samples.Select(Line));
        // Concurrent test runs share a single file. Retry briefly if a different writer has it open.
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            FileStream stream;
            try { stream = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read); }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(50 * (attempt + 1), ct);
                continue;
            }
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(batch);
            return;
        }
    }

    internal static string Line(AgentEvalSample sample) =>
        JsonSerializer.Serialize(sample, Json.OptionsWithoutIndent) + "\n";
}
