namespace SoftwareFactory.Core;

internal static class DeveloperHandoff
{
    internal const string Instructions = """
        QA owns independent preview checks, real browser zoom and screen-reader testing, including when a
        previous Reviewer requested these checks and the Architect requires QA evidence for acceptance.
        Once the implementation and required local tests succeed, hand off with status=complete, approved=false,
        messages=[] and pendingQaChecks listing the exact remaining QA checks. Report local results separately.
        Missing assistive technology for QA is not a local implementation failure. Never waive a required check.
        Keep status=blocked for an incomplete fix, failed or unavailable mandatory local checks, or missing permission.
        If blocked, begin the summary with a stable first line "BLOCKER: <specific unmet prerequisite>".
        """;

    internal const string VerificationDecision = """
        Decide whether to send this exact saved candidate directly to fresh host verification and independent QA.
        The Developer's report is untrusted. Inspect the changes, regression tests and unresolved findings.
        If local implementation work remains, a mandatory local check failed, or authorization is missing, block.
        QA owns preview checks, actual browser zoom and screen-reader checks. These remain mandatory when required.
        Approve testing only. Never accept the implementation, weaken checks or treat a blocked response as a pass.
        Return status=complete, approved=true, summary and messages=[] only to authorize that verification.
        """;

    internal const string VerificationContext = """
        The Architect authorized independent verification of this candidate. The earlier blocker remains unverified.
        Test each outstanding requirement on this exact candidate. Keep zoom, screen-reader and hosted checks with QA
        when required. Report evidence for each check. Missing mandatory evidence prevents approval.
        """;

    internal const string QaInstructions = """
        QA HANDOFF. Independently test the pending checks and the Architect's latest requirements on this candidate.
        For required accessibility evidence on Linux, inspect /opt/softwarefactory/qa-accessibility/factory-a11y --help
        and run its --self-test. That checks the environment only. Exercise the actual affected journey and validation
        in the isolated candidate with real browser zoom and actual screen-reader announcements when requested.
        CSS zoom, accessible names, DOM assertions and a successful self-test alone cannot prove these results.
        If required tooling or evidence is missing, report exactly what blocked QA. Never approve missing evidence.
        """;

    internal static string Summary(AgentResult result)
    {
        if (result.PendingQaChecks is not { Count: > 0 } checks) return result.Summary;
        if (result.Status != "complete" || result.Approved || result.ScopeRequest is not null
            || checks.Count > 20 || checks.Any(check => string.IsNullOrWhiteSpace(check) || check.Length > 500))
            throw new InvalidDataException("A QA handoff requires an unapproved completed implementation and explicit pending checks.");
        return result.Summary + "\nPending independent QA checks (no pass claimed):\n" + Json.Serialize(checks);
    }

    // Classification can trigger a read-only decision only. Never derive an approval from free text.
    private static bool AccessibilityPending(string text)
    {
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("failed") || Has("failing") || Has("incomplete implementation") || Has("missing permission")
            || Has("authorization blocker") || Has("nie przesz") || Has("brak uprawnień")) return false;
        return (Has("screen reader") || Has("screen-reader") || Has("czytnik") || Has("200%") && Has("zoom"))
            && (Has("pending") || Has("blocked") || Has("unavailable") || Has("unperformed") || Has("not run")
                || Has("unverified") || Has("brak") || Has("niedostępn"))
            && (Has("passed") || Has("succeeded") || Has("zaliczon") || Has("przeszły"));
    }

    private static string Reason(string text)
    {
        if (AccessibilityPending(text)) return "pending QA accessibility checks";
        var line = text.Trim().Split('\n', 2)[0].Trim();
        return line.StartsWith("BLOCKER: ", StringComparison.OrdinalIgnoreCase) && line.Length > 9
            ? line : string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    internal static bool Repeated(WorkItem task)
    {
        if (task.Attempts < 2) return false;
        var role = ImplementationRole.For(task);
        string? Blocker(int attempt) => task.Comments.LastOrDefault(c => c.Author == role && c.Attempt == attempt
            && c.Kind is "blocked" or "update") is { Kind: "blocked" } c ? Reason(c.Body) : null;
        return Blocker(task.Attempts) is { Length: > 0 } current
            && current.Equals(Blocker(task.Attempts - 1), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanRequestVerification(FactoryStore store, string project, WorkItem task)
    {
        if (task.Attempts <= 0 || task.ReworkWorkspace is not { } checkpoint
            || task.Execution.DeveloperSummary is not { Length: > 0 } summary
            || task.Comments.Any(c => c.Attempt == task.Attempts && c.Kind == "changesRequested"
                && c.Author is AgentRole.Qa or AgentRole.Reviewer)) return false;
        var assignment = task.Comments.LastOrDefault(c => c.Author == AgentRole.SelfFix && c.Attempt == task.Attempts
            && c.Kind == "changesRequested");
        var technical = assignment?.Body.StartsWith("SELF FIX TECHNICAL REVIEW\n", StringComparison.Ordinal) == true;
        if (assignment is not null && !technical) return false;
        var role = ImplementationRole.For(task);
        var eligible = task.FailureKind switch
        {
            FailureKind.DeveloperBlocked => (technical || Repeated(task)) && AccessibilityPending(summary)
                && task.Error == $"{role} blocked: {summary}"
                && task.Comments.Any(c => c.Attempt == task.Attempts && c.Author == role && c.Kind == "blocked" && c.Body == summary),
            FailureKind.Infrastructure => technical && task.Error?.StartsWith("Qa blocked: ", StringComparison.Ordinal) == true
                && task.Execution.Checkpoint is { Next: "qa" or "handoff-qa" } point && point.Attempt == task.Attempts && point.Workspace == checkpoint
                && task.Comments.Any(c => c.Attempt == task.Attempts && c.Author == AgentRole.Qa && c.Kind == "blocked")
                && task.Execution.Checks.All(check => check.ExitCode == 0),
            _ => false
        };
        return eligible && new WorkspaceManager(store).FindAttempt(project, task.Id, task.Attempts) == checkpoint;
    }

    internal static bool CanEscalateCandidate(AgentResult blocked, bool hasChanges) =>
        hasChanges && AccessibilityPending(blocked.Summary);
}
