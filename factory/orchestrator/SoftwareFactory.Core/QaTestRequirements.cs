using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

internal static partial class QaTestRequirements
{
    // Do not impose new annotations on unrelated legacy tests executed alongside the task.
    public static string[] NewSpecs(WorkspaceSnapshot workspace, WorkItem task) =>
        !Directory.Exists(Path.Combine(workspace.Root, "tests", "browser")) ? [] :
        WorkspaceManager.Changes(workspace, task)
            .Where(c => c.OriginalHash is null && c.NewHash is not null && BrowserSpec().IsMatch(c.Path))
            .Select(c => c.Path).ToArray();

    public static string? MissingEvidence(WorkItem task, IEnumerable<string> files, List<PlaywrightRun>? reports)
    {
        var criteria = task.AcceptanceCriteria.Select((_, index) => $"{task.Id}#{index + 1}").ToHashSet(StringComparer.Ordinal);
        var latest = (reports ?? []).OrderBy(r => r.At).SelectMany(r => r.Scenarios)
            .Where(s => s.File is not null).GroupBy(s => s.Id).Select(g => g.Last())
            .ToLookup(s => s.File!, StringComparer.OrdinalIgnoreCase);
        var missing = files.Where(file =>
        {
            var results = latest[file].ToList();
            return !results.Any(s => s.Status is "passed" or "flaky")
                || results.Any(s => s.Status == "failed" || s.Description is null
                    || s.RequirementId is null || !criteria.Contains(s.RequirementId));
        }).ToArray();
        return missing.Length == 0 ? null :
            "Brakuje zaliczonego testu Playwright, opisu lub poprawnego identyfikatora kryterium w nowych scenariuszach E2E. " +
            "Sprawdź wyniki, uzupełnij adnotacje requirement i description i uruchom ponownie pliki " +
            string.Join(", ", missing.Take(12).Select(file => TestScenario.CleanText(file, 250) ?? "tests/browser"));
    }

    [GeneratedRegex(@"^tests/browser/.+\.(?:spec|test)\.[cm]?[jt]sx?$", RegexOptions.IgnoreCase)]
    private static partial Regex BrowserSpec();
}
