using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SoftwareFactory.Core;

/// <summary>Routes a reproduced source regression only with independent host evidence.</summary>
internal static partial class DeploymentRegressionRecovery
{
    internal sealed record Route(string BugId, string TaskId, string TestPath)
    {
        private string Kind => TestPath.StartsWith("src/", StringComparison.Ordinal) ? "launch regression"
            : TestPath.EndsWith(".csproj", StringComparison.Ordinal) ? "NETSDK1013" : "browser regression";
        public string Summary => $"{BugId}: {Kind} in {TestPath} assigned to {TaskId}. Deployment remains gated by full verification and Reviewer approval.";
    }

    public static Route? TryRoute(FactoryStore store, ProjectState state)
    {
        const string prefix = "Deployer blocked: ";
        var stage = state.Deployment;
        if (stage.Status != WorkStatus.Failed || stage.ReworkWorkspace is not { } checkpoint
            || state.Plan is not { Tasks.Count: < 100 } plan || plan.Tasks.Any(t => t.Status != WorkStatus.Done)) return null;

        if (stage.FailureKind == FailureKind.Quality)
            return TryLaunchSource(store, state, plan, checkpoint, hostFailure: true);
        if (stage.FailureKind is not (FailureKind.Infrastructure or FailureKind.None)
            || stage.Error?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        if (stage.SourceRegression?.TestPath?.StartsWith("src/", StringComparison.Ordinal) == true)
            return TryLaunchSource(store, state, plan, checkpoint, hostFailure: false);
        var report = stage.SourceRegression ?? RecoverLegacyReport(stage.Error[prefix.Length..]);
        if (report is null) return TryLaunchSource(store, state, plan, checkpoint, hostFailure: false);
        if (report?.TestPath is not { Length: <= 240 } testPath
            || testPath.Split('/').Any(part => part is "." or "..")
            || !plan.Tasks.Any(t => t.OwnedPaths.Any(p => testPath == p || testPath.StartsWith(p + "/", StringComparison.Ordinal)))) return null;
        var framework = ProjectPattern().IsMatch(testPath);
        if (framework)
        {
            if (!stage.Error.Contains("NETSDK1013", StringComparison.Ordinal)
                || !plan.Verification.Any(c => c.FileName == "dotnet" && c.WorkingDirectory == "."
                    && c.Arguments is ["test", var path, ..] && path == testPath)) return null;
        }
        else if (!TestPathPattern().IsMatch(testPath)) return null;

        var bug = BugTracker.FindTicket(state, report.BugId);
        if (bug is not { TaskId: "deployment", Status: BugStatus.Open, SourceRepairTaskId: null }
            || !BugTracker.Findings(bug).Any(f => f.Author is null && HasHostEvidence(f.Body, testPath, plan, framework))) return null;

        try
        {
            var workspace = FactoryStore.SafePath(store.WorkspacePath(state.Name, "deployment"), FactoryStore.ValidateId(checkpoint));
            var file = FactoryStore.SafePath(store.ProjectPath(state.Name), testPath);
            if (!Directory.Exists(workspace) || !File.Exists(workspace + ".baseline.json")
                || !File.Exists(file) || (framework && !MissingFramework(file))) return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or XmlException or UnauthorizedAccessException) { return null; }

        return Assign(state, bug, testPath, stage.Error[prefix.Length..]);
    }

    private static Route Assign(ProjectState state, BugTicket bug, string testPath, string reason)
    {
        var stage = state.Deployment;
        var repair = SprintPlanner.AddRegressionRepair(state,
            $"{bug.Id}: {reason}\nThe original host wrapper failure is preserved in the linked ticket. The deployment ticket stays open until wrapper tests and deployment review pass.", testPath);
        bug.SourceRepairTaskId = repair.Id;
        bug.UpdatedAt = DateTimeOffset.UtcNow;
        stage.Status = WorkStatus.Pending; // still gated, with the previously saved scripts checkpoint
        stage.FailureKind = FailureKind.None;
        return new(bug.Id, repair.Id, testPath);
    }

    // A retry can follow an operator correction. Never create a repair task from a stale log
    // once the accepted project declares its framework or imports shared properties.
    private static bool MissingFramework(string file)
    {
        using var reader = XmlReader.Create(file, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256_000
        });
        var project = XElement.Load(reader);
        return project.Name.LocalName == "Project" && !project.Descendants().Any(e =>
            e.Name.LocalName is "TargetFramework" or "TargetFrameworks" or "Import");
    }

    private static DeploymentSourceRegression? RecoverLegacyReport(string summary)
    {
        // Old records contain only prose. Require one explicit reproduced ticket and one precise
        // test-file location; the same test must also appear in the independent host failure.
        var framework = summary.Contains("NETSDK1013", StringComparison.Ordinal);
        var bugs = (framework ? ProjectBugPattern() : LegacyBugPattern()).Matches(summary).Select(m => m.Groups["id"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var tests = (framework ? ProjectCommandPattern() : LegacyTestPattern()).Matches(summary).Select(m => m.Groups["path"].Value).Distinct(StringComparer.Ordinal).ToArray();
        return bugs.Length == 1 && tests.Length == 1 ? new(bugs[0], tests[0]) : null;
    }

    private static bool TryReadHostFailure(string description, out CommandSpec command, out string output)
    {
        command = null!;
        output = "";
        if (!description.StartsWith("Verification failed (1): ", StringComparison.Ordinal)) return false;
        const string marker = "\nCommand: ";
        var commandStart = description.IndexOf(marker, StringComparison.Ordinal);
        if (commandStart < 0) return false;
        commandStart += marker.Length;
        var commandEnd = description.IndexOf("\n}", commandStart, StringComparison.Ordinal);
        if (commandEnd < 0) return false;
        commandEnd += 2;
        try { command = Json.Parse<CommandSpec>(description[commandStart..commandEnd]); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
        output = description[commandEnd..];
        return command.Arguments is not null;
    }

    private static bool HasHostEvidence(string description, string testPath, FactoryPlan plan, bool framework)
    {
        if (!TryReadHostFailure(description, out var command, out var output)) return false;
        var wrapper = DeploymentValidator.IsTestWrapper(command, windows: true) || DeploymentValidator.IsTestWrapper(command, windows: false);
        if (framework)
        {
            if (!wrapper && !(command.Arguments is [DeploymentValidator.LaunchHarnessFile]
                && command.FileName == "node" && DeploymentValidator.IsLaunchHarness(command))) return false;
            foreach (var line in output.Split('\n'))
            {
                var diagnostic = line.IndexOf("error NETSDK1013: The TargetFramework value ''", StringComparison.Ordinal);
                if (diagnostic < 0) continue;
                var failure = line[diagnostic..].Replace(@"\\", "/").Replace('\\', '/');
                if (failure.Contains($"[{testPath}]", StringComparison.Ordinal)
                    || failure.Contains($"/{testPath}]", StringComparison.Ordinal)) return true;
            }
            return false;
        }
        if (!wrapper) return false;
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
    private const string ProjectPath = @"tests/(?:[\w.-]+/)*[\w.-]+\.csproj";

    [GeneratedRegex(@"\A" + ProjectPath + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex(@"\b(?:reproduced\s+(?<id>bug-[0-9]{4,})|(?<id>bug-[0-9]{4,})\s+reproduced)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProjectBugPattern();

    [GeneratedRegex(@"\bdotnet test (?<path>" + ProjectPath + @")(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectCommandPattern();

    [GeneratedRegex(@"\b(?<id>bug-[0-9]{4,})\s+reproduced\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyBugPattern();

    [GeneratedRegex(@"\b(?<path>" + TestPattern + @"):[0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyTestPattern();

    [GeneratedRegex(@"^[ \t]*[0-9]+\)[ \t]+(?<path>[^:\r\n]+):[0-9]+:[0-9]+[ \t]+›", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PlaywrightFailurePattern();

    [GeneratedRegex(@"^[ \t]*(?:Test timeout of |TimeoutError:|Error: expect\()", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AssertionPattern();
}
