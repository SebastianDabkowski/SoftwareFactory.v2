namespace SoftwareFactory.Core;

public sealed record ReviewFinding(string Severity, string Scope, string Summary, string Evidence, int? Criterion = null);
public sealed record DeferredFinding(string Id, DateTimeOffset At, AgentRole Author, int Attempt, ReviewFinding Finding);

internal static class TaskReview
{
    internal const string Instructions = """
        TASK REVIEW CONTRACT. The assigned behavior, owner feedback and numbered acceptance criteria define scope.
        For every actual defect include a findings array item with severity, scope, summary, evidence and criterion.
        Example: {"severity":"major","scope":"criterion","criterion":2,"summary":"Saved item disappears","evidence":"Reload loses the item in the required journey"}.
        severity: critical (security, privacy, integrity, lost data), major (broken required behavior, regression,
        missing mandatory evidence), minor (low-impact polish, optional hardening, unrelated enhancement).
        scope: criterion (one-based criterion), regression, security, dataIntegrity, improvement or outOfScope.
        Use null criterion for unrelated suggestions. Include a concrete reproduction or source/test evidence.
        Use Polish for the short finding summaries. List all actionable findings together. No findings means [].
        Reject critical or major defects. Unmet criteria, regressions, security, data integrity and missing evidence always block.
        Minor improvement/outOfScope alone belongs in the nonblocking backlog. Approve if all required gates pass.
        Never request extra file access for optional work. File access is not permission to broaden business scope.
        On rework verify each earlier correction against the current candidate, its regression tests and side effects.
        State which earlier findings are resolved or still reproducible. Do not reopen resolved items without new evidence.
        Check all mandatory criteria and genuinely new blocking defects. Do not turn unrelated ideas into new requirements.
        """;

    internal static string Focus(WorkItem task)
    {
        var decision = task.Comments.LastOrDefault(c => c.Kind == "reviewDecision");
        var business = task.Comments.LastOrDefault(c => c.Kind == "businessDecision" && c.Attempt == decision?.Attempt);
        var last = task.Comments.LastOrDefault(IsRejection);
        return (decision is null ? "" : "\nArchitect review decision (within the original requirements):\n"
            + (business is null ? "" : $"Binding BA decision: {business.Body}\n") + decision.Body)
            + (last is null ? "" : "\nVerify the previous corrections first. Prior finding, not proof it still occurs:\n" + last.Body);
    }

    private static bool IsRejection(TicketComment c) =>
        c.Author is AgentRole.Qa or AgentRole.Reviewer && c.Kind == "changesRequested" && c.Attempt > 0;

    internal static bool NeedsDecision(WorkItem task)
    {
        var previous = task.Comments.FindLastIndex(c => c.Kind == "reviewDecision");
        return task.Comments.Skip(previous + 1).Where(IsRejection).Select(c => c.Attempt).Distinct().Take(3).Count() == 3;
    }

    internal static bool RepeatedAfterDecision(WorkItem task, bool hasEvidence)
    {
        var lastDecision = task.Comments.FindLastIndex(c => c.Kind == "reviewDecision");
        if (lastDecision < 0) return false;
        var after = task.Comments.Skip(lastDecision + 1).Where(IsRejection).ToList();
        if (after.LastOrDefault() is not { } last) return false;
        bool Same(TicketComment c) => c.Author == last.Author && c.Body.Trim().Equals(last.Body.Trim(), StringComparison.OrdinalIgnoreCase);
        // A legacy one-line rejection has no evidence. Require confirmation in another distinct
        // attempt before concluding that it describes the very same defect.
        return (hasEvidence || after.Any(c => c.Attempt != last.Attempt && Same(c))) &&
            task.Comments.Take(lastDecision).Any(c => IsRejection(c) && Same(c));
    }

    internal static bool CanDefer(ReviewFinding finding) => finding is
        { Severity: "minor", Scope: "improvement" or "outOfScope", Criterion: null };

    // Missing or malformed classifications must never transform an independent rejection into an approval.
    internal static void Classify(WorkItem task, AgentResult result)
    {
        if (result.Findings is not { Count: > 0 } findings) return;
        if (findings.Count > 40 || findings.Any(f => f is null ||
            f.Severity is not ("critical" or "major" or "minor") ||
            f.Scope is not ("criterion" or "regression" or "security" or "dataIntegrity" or "improvement" or "outOfScope") ||
            string.IsNullOrWhiteSpace(f.Summary) || f.Summary.Length > 1200 ||
            string.IsNullOrWhiteSpace(f.Evidence) || f.Evidence.Length > 2400 ||
            f.Criterion is int number && (number <= 0 || number > task.AcceptanceCriteria.Count)))
        {
            result.Approved = false;
            result.Findings = null;
            result.Summary = "Niepełna klasyfikacja uwag. Wymagana ponowna weryfikacja.\n" + result.Summary;
            return;
        }
        var blocking = findings.Where(f => !CanDefer(f)).ToArray();
        if (blocking.Length == 0) return;
        static string Scope(string scope) => scope switch
        {
            "criterion" => "kryterium", "regression" => "regresja", "security" => "bezpieczeństwo",
            "dataIntegrity" => "integralność danych", "improvement" => "usprawnienie", _ => "poza zakresem"
        };
        result.Approved = false;
        result.Summary = string.Join("\n", blocking.Select(f =>
            $"[{(f.Severity == "critical" ? "Krytyczny" : "Poważny")} · {Scope(f.Scope)}{(f.Criterion is null ? "" : $" #{f.Criterion}")}] {f.Summary} — {f.Evidence}"))
            + "\n" + result.Summary;
    }

    internal static void SaveBacklog(WorkItem task, AgentRole author, AgentResult result)
    {
        foreach (var finding in result.Findings ?? [])
        {
            if (!CanDefer(finding) || task.DeferredFindings.Any(d =>
                d.Finding.Summary.Trim().Equals(finding.Summary.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            var item = new DeferredFinding(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, author, task.Attempts, finding);
            task.DeferredFindings.Add(item);
            task.Comments.Add(new(item.Id, item.At, author, "deferred",
                $"Drobna uwaga do backlogu · {finding.Summary}\n{finding.Evidence}", task.Attempts));
        }
    }
}
