using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

internal static class QaInfrastructureBlock
{
    // Used only within one QA pass. Never publish the comparison key or derive approval from it.
    internal static string? Signature(AgentResult report)
    {
        if (report.Findings is { Count: > 0 }) return null;
        var text = string.Join(' ', report.Summary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (ContainsAny(text, "disk is full", "disk full", "no space left on device", "ENOSPC", "brak miejsca na dysku"))
            return "disk-full";

        // QA can describe the same omitted runner variables in a different order with different
        // surrounding test results on every call. Match names only, never values.
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var clause in text.Split(['.', ';', '!', '?'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!ContainsAny(clause, "missing", "absent", "unset", "not set", "not provided", "not supplied",
                "not injected", "not configured", "not present", "undefined", "unavailable", "brak", "nie ustawion",
                "nie przekazan", "niedostępn", "nie skonfigurowan")) continue;
            foreach (Match match in Regex.Matches(clause, @"\b[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+\b", RegexOptions.NonBacktracking))
                if (ContainsAny(match.Value, "PREVIEW_", "QA_", "VITE_", "FACTORY_") ||
                    ContainsAny(clause, "environment variable", "env var", "zmienn"))
                    missing.Add(match.Value);
        }
        if (missing.Count > 0) return "missing-env:" + string.Join(',', missing);

        // For other infrastructure reports, require the same message, not just a common tool name.
        return ContainsAny(text, "infrastructure", "infrastruktur", "docker", "containerd", "xvfb", "test runner",
                "environment variable", "zmienn", "playwright browser", "browser executable", "hosted preview",
                "qa preview", "dev preview", "disposable preview", "podgląd", "econnrefused", "eaddrinuse")
            ? text : null;
    }

    private static bool ContainsAny(string text, params string[] phrases) =>
        phrases.Any(phrase => text.Contains(phrase, StringComparison.OrdinalIgnoreCase));
}
