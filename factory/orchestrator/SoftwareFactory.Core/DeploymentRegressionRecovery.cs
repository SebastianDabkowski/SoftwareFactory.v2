using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

/// <summary>Routes a reported browser regression only with corroborating host wrapper evidence.</summary>
internal static partial class DeploymentRegressionRecovery
{
    internal sealed record Route(string BugId, string TaskId, string TestPath)
    {
        public string Summary => $"{BugId}: browser regression in {TestPath} assigned to {TaskId}. Deployment remains gated by full verification and Reviewer approval.";
    }

    public static Route? TryRoute(FactoryStore store, ProjectState state)
    {
        const string prefix = "Deployer blocked: ";
        var stage = state.Deployment;
        if (stage.Status != WorkStatus.Failed || stage.FailureKind is not (FailureKind.Infrastructure or FailureKind.None)
            || stage.Error?.StartsWith(prefix, StringComparison.Ordinal) != true || stage.ReworkWorkspace is not { } checkpoint
            || state.Plan is not { Tasks.Count: < 100 } plan || plan.Tasks.Any(t => t.Status != WorkStatus.Done)) return null;

        var report = stage.SourceRegression ?? RecoverLegacyReport(stage.Error[prefix.Length..]);
        if (report?.TestPath is not { Length: <= 240 } testPath || !TestPathPattern().IsMatch(testPath)
            || testPath.Split('/').Any(part => part is "." or "..")
            || !plan.Tasks.Any(t => t.OwnedPaths.Any(p => testPath == p || testPath.StartsWith(p + "/", StringComparison.Ordinal)))) return null;

        var bug = state.Bugs.SingleOrDefault(b => b.Id.Equals(report.BugId, StringComparison.OrdinalIgnoreCase)
            && b.TaskId == "deployment" && b.ReportedBy is null && b.Status == BugStatus.Open && b.SourceRepairTaskId is null);
        if (bug is null || !HasHostEvidence(bug.Description, testPath, plan)) return null;

        try
        {
            var workspace = FactoryStore.SafePath(store.WorkspacePath(state.Name, "deployment"), FactoryStore.ValidateId(checkpoint));
            if (!Directory.Exists(workspace) || !File.Exists(workspace + ".baseline.json")
                || !File.Exists(FactoryStore.SafePath(store.ProjectPath(state.Name), testPath))) return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) { return null; }

        var repair = SprintPlanner.AddRegressionRepair(state,
            $"{bug.Id}: {stage.Error[prefix.Length..]}\nThe original host wrapper failure is preserved in the linked ticket. The deployment ticket stays open until wrapper tests and deployment review pass.",
            testPath);
        bug.SourceRepairTaskId = repair.Id;
        bug.UpdatedAt = DateTimeOffset.UtcNow;
        stage.Status = WorkStatus.Pending; // still gated, with the previously saved scripts checkpoint
        stage.FailureKind = FailureKind.None;
        return new(bug.Id, repair.Id, testPath);
    }

    private static DeploymentSourceRegression? RecoverLegacyReport(string summary)
    {
        // Old records contain only prose. Require one explicit reproduced ticket and one precise
        // test-file location; the same test must also appear in the independent host failure.
        var bugs = LegacyBugPattern().Matches(summary).Select(m => m.Groups["id"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var tests = LegacyTestPattern().Matches(summary).Select(m => m.Groups["path"].Value).Distinct(StringComparer.Ordinal).ToArray();
        return bugs.Length == 1 && tests.Length == 1 ? new(bugs[0], tests[0]) : null;
    }

    private static bool HasHostEvidence(string description, string testPath, FactoryPlan plan)
    {
        if (!description.StartsWith("Verification failed (1): ", StringComparison.Ordinal)) return false;
        const string marker = "\nCommand: ";
        var commandStart = description.IndexOf(marker, StringComparison.Ordinal);
        if (commandStart < 0) return false;
        commandStart += marker.Length;
        var commandEnd = description.IndexOf("\n}", commandStart, StringComparison.Ordinal);
        if (commandEnd < 0) return false;
        commandEnd += 2;
        CommandSpec command;
        try { command = Json.Parse<CommandSpec>(description[commandStart..commandEnd]); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
        if (!DeploymentValidator.IsTestWrapper(command, windows: true) && !DeploymentValidator.IsTestWrapper(command, windows: false)) return false;

        var output = description[commandEnd..];
        for (var match = PlaywrightFailurePattern().Match(output); match.Success;)
        {
            var next = match.NextMatch();
            var path = match.Groups["path"].Value.Replace('\\', '/');
            if (path == testPath || plan.Verification.Any(c => c.WorkingDirectory.StartsWith("tests/", StringComparison.Ordinal)
                && c.WorkingDirectory + "/" + path == testPath))
            {
                var failure = output[(match.Index + match.Length)..(next.Success ? next.Index : output.Length)];
                if (!DockerQaPreflight.IsReadOnlyStorage(failure)
                    && !failure.Contains("no space left on device", StringComparison.OrdinalIgnoreCase)
                    && !failure.Contains("Executable doesn't exist", StringComparison.OrdinalIgnoreCase)
                    && AssertionPattern().IsMatch(failure)) return true;
            }
            match = next;
        }
        return false;
    }

    [GeneratedRegex(@"\A" + TestPattern + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex TestPathPattern();
    private const string TestPattern = @"tests/(?:[\w.-]+/)*[\w.-]+\.spec\.[cm]?[jt]sx?";

    [GeneratedRegex(@"\b(?<id>bug-[0-9]{4,})\s+reproduced\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyBugPattern();

    [GeneratedRegex(@"\b(?<path>" + TestPattern + @"):[0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyTestPattern();

    [GeneratedRegex(@"^[ \t]*[0-9]+\)[ \t]+(?<path>[^:\r\n]+):[0-9]+:[0-9]+[ \t]+›", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PlaywrightFailurePattern();

    [GeneratedRegex(@"^[ \t]*(?:Test timeout of |TimeoutError:|Error: expect\()", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AssertionPattern();
}
