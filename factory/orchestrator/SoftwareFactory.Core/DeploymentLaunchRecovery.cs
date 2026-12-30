using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

internal static partial class DeploymentRegressionRecovery
{
    // Match an independent review to the actual launch command. A Deployer summary
    // by itself cannot create work or authorize a path in the accepted application.
    private static Route? TryLaunchSource(FactoryStore store, ProjectState state, FactoryPlan plan,
        string checkpoint, bool hostFailure)
    {
        var stage = state.Deployment;
        if (stage.Error is not { } error || stage.Attempts <= 0) return null;
        var report = stage.SourceRegression;
        var tickets = state.Bugs.Where(b => b is { TaskId: "deployment", Status: BugStatus.Open,
            SourceRepairTaskId: null, MergedIntoBugId: null, LogFingerprint: null });
        if (!hostFailure)
        {
            var ids = TicketId().Matches(error).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (report is null && ids.Length != 1 || ids.Length > 1) return null;
            var id = report?.BugId ?? ids.FirstOrDefault();
            if (ids.Length == 1 && !ids[0].Equals(id, StringComparison.OrdinalIgnoreCase)) return null;
            tickets = tickets.Where(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        var candidates = new List<(BugTicket Bug, string Path)>();
        foreach (var bug in tickets)
        {
            var findings = BugTracker.Findings(bug).ToArray();
            var evidence = findings.LastOrDefault(c => c.Author is null
                && c.Body.StartsWith("Verification failed (", StringComparison.Ordinal));
            if (evidence is null || evidence.Attempt != stage.Attempts - (hostFailure ? 0 : 1)
                || hostFailure && !evidence.Body.Equals(error.Trim(), StringComparison.Ordinal)
                || !TryReadHostFailure(evidence.Body, out var command, out var output)
                || command.FileName != "node" || command.Arguments is not [DeploymentValidator.LaunchHarnessFile]
                || !DeploymentValidator.IsLaunchHarness(command)) continue;

            var review = findings.LastOrDefault(c => c.Author is AgentRole.Qa or AgentRole.Reviewer
                && c.Attempt > 0 && c.Attempt <= evidence.Attempt);
            if (review is null) continue;
            var paths = SourcePaths(review.Body);
            if (!hostFailure)
            {
                var reported = report is null ? SourcePaths(error) : [report.TestPath];
                if (reported.Length != 1) continue;
                paths = paths.Where(path => path == reported[0]).ToArray();
            }
            foreach (var path in paths)
            {
                if (path.Length > 240 || path.Split('/').Any(part => part is "." or "..")
                    || !plan.Tasks.Any(t => !t.IsRepair && t.OwnedPaths.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal)))
                    || !MatchesLaunchAssertion(output, path, review.Body)) continue;
                candidates.Add((bug, path));
            }
        }

        if (candidates.Count != 1) return null;
        var (ticket, source) = candidates[0];
        try
        {
            if (new WorkspaceManager(store).FindAttempt(state.Name, "deployment", stage.Attempts) != checkpoint) return null;
            var workspace = FactoryStore.SafePath(store.WorkspacePath(state.Name, "deployment"), FactoryStore.ValidateId(checkpoint));
            if (!File.Exists(FactoryStore.SafePath(workspace, DeploymentValidator.LaunchHarnessFile))) return null;
            var baseline = Json.Parse<Dictionary<string, string>>(File.ReadAllText(FactoryStore.SafePath(
                store.WorkspacePath(state.Name, "deployment"), checkpoint + ".baseline.json")));
            if (!baseline.TryGetValue(source, out var expected)) return null;
            foreach (var root in new[] { store.ProjectPath(state.Name), workspace })
            {
                using var file = File.OpenRead(FactoryStore.SafePath(root, source));
                if (Convert.ToHexString(SHA256.HashData(file)) != expected) return null;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException or UnauthorizedAccessException)
        { return null; }
        return Assign(state, ticket, source, $"The host's launch check confirmed the reviewed defect in {source}. See the linked ticket for evidence.");
    }

    private static bool MatchesLaunchAssertion(string output, string path, string review)
    {
        const string prefix = "[verify-launch] FAILED: ";
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var assertion = line[prefix.Length..];
            if (ProxyConfig(path) && review.Contains("proxy", StringComparison.OrdinalIgnoreCase)
                && ProxyFailure().IsMatch(assertion)) return true;
            if (SourcePaths(assertion) is [var exact] && exact == path && AssertionFailure().IsMatch(assertion))
                return true;
        }
        return false;
    }

    internal static bool ProxyConfig(string path) => ViteConfig().IsMatch(path);

    private static string[] SourcePaths(string text) => SourceFile().Matches(text)
        .Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();

    [GeneratedRegex(@"\bbug-[0-9]{4,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TicketId();

    [GeneratedRegex(@"(?<![\w./\\-])src/(?:[\w.-]+/)*[\w.-]+\.(?:[cm]?[jt]sx?|cs|vue|svelte|css|html|py|go|java|rs)(?![\w./\\-])", RegexOptions.CultureInvariant)]
    private static partial Regex SourceFile();

    [GeneratedRegex(@"\Asrc/frontend/(?:[\w.-]+/)*vite\.config\.[cm]?[jt]s\z", RegexOptions.CultureInvariant)]
    private static partial Regex ViteConfig();

    [GeneratedRegex(@"\bproxy\b.*\b(?:token|secret|credential|query string)\b.*\b(?:appeared in|leaked|exposed|logged|printed)\b.*\b(?:output|log[s]?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProxyFailure();

    [GeneratedRegex(@"\b(?:assertion failed|expected|mismatch)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssertionFailure();
}
