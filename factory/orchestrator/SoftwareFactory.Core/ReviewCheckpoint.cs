using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoftwareFactory.Core;

// Host-only evidence. A new task or a changed source tree cannot inherit a previous approval.
public sealed record ReviewCheckpoint(int Attempt, string Workspace, string Next, string Fingerprint)
{
    internal static ReviewCheckpoint Capture(WorkItem task, WorkspaceSnapshot workspace, string next, CancellationToken ct)
    {
        var files = WorkspaceManager.Hashes(workspace.Root, SourcePolicy.CanVersion, ct);
        var evidence = Json.Serialize(new
        {
            task.Id, task.Title, task.Description, task.AcceptanceCriteria, task.Verification,
            files = files.OrderBy(f => f.Key, StringComparer.Ordinal)
        });
        return new(task.Attempts, Path.GetFileName(workspace.Root), next,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence))));
    }

    // Older engines lost ReworkWorkspace on a transport error. Require a matching QA error in the host
    // journal, a completed developer handoff and passing checks, then restore only that numbered attempt.
    internal static bool LegacyQaFailure(FactoryStore store, string project, WorkItem task)
    {
        if (task.FailureKind != FailureKind.Infrastructure || task.Error is not { } error
            || !PiAgentRunner.IsTransientTransportError(error) || task.Execution.QaSummary is not null
            || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary) || task.Execution.Checks.Any(c => c.ExitCode != 0))
            return false;
        var path = FactoryStore.SafePath(store.HistoryPath(project), "events.jsonl");
        if (!File.Exists(path)) return false;
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = Math.Max(0, file.Length - 16 * 1024 * 1024);
        using var reader = new StreamReader(file);
        if (file.Position > 0) reader.ReadLine();
        bool qaError = false, failed = false;
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains(task.Id, StringComparison.Ordinal) ||
                !(line.Contains("agent.error") || line.Contains("task.failed") || line.Contains("task.started"))) continue;
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (row.GetProperty("taskId").GetString() != task.Id) continue;
            var data = row.GetProperty("data");
            switch (row.GetProperty("kind").GetString())
            {
                case "task.started": qaError = failed = false; break;
                case "agent.error":
                    qaError = row.GetProperty("agent").GetString() == "Qa" && data.GetProperty("error").GetString() == error;
                    break;
                case "task.failed":
                    failed = qaError && data.GetProperty("attempts").GetInt32() == task.Attempts && data.GetProperty("error").GetString() == error;
                    break;
            }
        }
        return failed;
    }
}
