using SoftwareFactory.Core;

internal sealed record ProjectProgress(int Completed, int Total);

internal static class ProjectBoard
{
    internal static ProjectProgress Progress(FactoryStore store, ProjectState state)
    {
        IReadOnlyList<PanelSubmission> entries;
        try { entries = new FeedbackInbox(store).Submissions(state); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { entries = []; } // Same fallback as the project detail view.
        if (entries.Count == 0)
        {
            var tasks = state.Plan?.Tasks ?? [];
            var bugs = state.Bugs.Where(b => b.MergedIntoBugId is null).ToArray();
            return new(tasks.Count(t => t.Status == WorkStatus.Done) + bugs.Count(b => b.Status == BugStatus.Resolved),
                tasks.Count + bugs.Length);
        }
        // Owner submissions may already be represented by tasks or merged tickets.
        var empty = new Dictionary<string, UsageTotals>();
        var board = Build(state, entries, empty, empty);
        return new(board.Tasks.Completed + board.Bugs.Completed, board.Tasks.Total + board.Bugs.Total);
    }

    public static BoardView Build(ProjectState state, IReadOnlyList<PanelSubmission> entries, IReadOnlyDictionary<string, UsageTotals> usage,
        IReadOnlyDictionary<string, UsageTotals> bugUsage, IReadOnlyDictionary<string, TaskTiming>? timings = null)
    {
        var tasks = state.Plan?.Tasks ?? [];
        var bugs = state.Bugs.Where(bug => bug.MergedIntoBugId is null).ToArray();
        var mergedBugIds = state.Bugs.Where(bug => bug.MergedIntoBugId is not null)
            .ToLookup(bug => bug.MergedIntoBugId!, bug => bug.Id, StringComparer.Ordinal);
        var tasksById = tasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var sprints = state.Sprints.OrderByDescending(sprint => sprint.Number).ToArray();
        var decisions = state.Feedback.Receipts.SelectMany(receipt => receipt.Notes.Where(n => n.Submission is not null)
            .Select(n => (n.Submission!.Id, Receipt: receipt, Decision: receipt.Decisions.FirstOrDefault(d => d.NoteId == n.Id))))
            .GroupBy(pair => pair.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var needs = entries.Where(item => item.Kind == "need").Select(item =>
        {
            var (_, receipt, decision) = decisions.GetValueOrDefault(item.Id);
            var business = receipt?.NeedDecisions?.FirstOrDefault(d => d.NoteId == decision?.NoteId);
            var reason = !string.IsNullOrWhiteSpace(business?.Reason) && business.Reason != decision?.Reason
                ? $"BA — {business.Reason}\nArchitekt — {decision?.Reason}" : decision?.Reason;
            return new ProjectNeed(item.Id, item.Description, item.CreatedAt, decision?.Outcome, FactoryDiagnostics.Clip(reason),
                decision?.TaskIds ?? [], FactoryDiagnostics.Clip(receipt?.Analysis));
        }).ToArray();
        var submissions = entries.Where(item => item.Kind != "need" && item.ReplyTo is null).Select(item =>
        {
            var saved = decisions.GetValueOrDefault(item.Id);
            var reply = entries.Where(entry => entry.ReplyTo == "owner-" + item.Id).OrderByDescending(entry => entry.CreatedAt).FirstOrDefault();
            var replyDecision = reply is null ? null : decisions.GetValueOrDefault(reply.Id).Decision;
            var effective = replyDecision ?? saved.Decision;
            var ids = effective?.TaskIds ?? [];
            var done = effective?.Outcome == FeedbackOutcome.Accepted && ids.Count > 0 && ids.All(id => StatusOf(id) == WorkStatus.Done);
            return new BoardSubmission(item.Id, item.Kind, item.Title, item.Description, item.CreatedAt, item.ImageMimeType is not null,
                effective?.Outcome, FactoryDiagnostics.Clip(effective?.Reason), ids, done,
                effective?.Outcome == FeedbackOutcome.NeedsClarification && (reply is null || replyDecision is not null));
        }).ToArray();
        var acceptedByTask = submissions.Where(s => s.Outcome == FeedbackOutcome.Accepted)
            .SelectMany(s => s.TaskIds.Select(id => (TaskId: id, Submission: s))).ToLookup(pair => pair.TaskId, pair => pair.Submission, StringComparer.Ordinal);
        var represented = new HashSet<string>(StringComparer.Ordinal);
        var cards = new List<BoardCard>();
        foreach (var task in tasks)
        {
            var linked = acceptedByTask[task.Id].ToArray();
            foreach (var request in linked.Where(s => s.Kind == "task")) represented.Add(request.Id);
            // A request merged into an existing task does not retroactively change its author.
            var fromNeed = task.FeedbackId is not null && needs.Any(need => need.TaskIds.Contains(task.Id)
                && decisions.GetValueOrDefault(need.Id).Receipt?.Id == task.FeedbackId);
            var author = task.FeedbackId is not null && !fromNeed ? "Owner" : task.IsRepair ? "Host" : "Architect";
            var sprint = sprints.FirstOrDefault(s => s.TaskIds.Contains(task.Id));
            var timing = timings?.GetValueOrDefault(task.Id);
            var related = bugs.Where(b => b.TaskId == task.Id || b.SourceRepairTaskId == task.Id).Select(b => b.Id).ToArray();
            cards.Add(new(task.Id, task.Id, "task", task.Title, FactoryDiagnostics.Clip(task.Description), Column(task.Status, task.Execution.Phase),
                author, sprint?.Id, task.Status == WorkStatus.Done, task.Status == WorkStatus.Failed ? "Wymaga poprawki lub wznowienia" : null,
                FactoryDiagnostics.Clip(task.Error), task.AcceptanceCriteria.Take(20).Select(c => FactoryDiagnostics.Clip(c)).OfType<string>().ToArray(),
                task.DependsOn, related, linked.Select(s => s.Id).ToArray(), task.Execution.CodeQuality, usage.GetValueOrDefault(task.Id),
                task.StartTask ?? timing?.StartedAt, task.EndTask ?? timing?.EndedAt,
                task.SessionStart ?? timing?.Latest?.StartedAt, task.SessionEnd ?? timing?.Latest?.EndedAt,
                TaskComments(task), Timing: timing));
        }
        foreach (var bug in bugs)
        {
            // Structured owner-bug tickets retain this submission marker in their description,
            // including older tickets and aggregated deployment feedback. Do not match by title alone.
            var linked = acceptedByTask[bug.TaskId].Where(s => bug.Description.Contains($"[zgłoszenie {s.Id}]", StringComparison.Ordinal)).ToArray();
            foreach (var request in linked) represented.Add(request.Id);
            var resolved = bug.Status == BugStatus.Resolved;
            var repairId = bug.SourceRepairTaskId is { } source && StatusOf(source) == WorkStatus.Running ? source : bug.TaskId;
            var work = StatusOf(repairId);
            var column = resolved ? "closed" : work == WorkStatus.Running && (bug.Status == BugStatus.InProgress || repairId != bug.TaskId || bug.TaskId == "deployment")
                ? Column(WorkStatus.Running, PhaseOf(repairId)) : "todo";
            var sprint = sprints.FirstOrDefault(s => s.Id == bug.CreatedInSprintId || s.BugIds.Contains(bug.Id) || bug.SprintIds.Contains(s.Id));
            // A routed regression may be actively worked in the source test sprint before the
            // virtual deployment ticket is explicitly linked to that sprint.
            sprint ??= column != "todo" && !resolved ? sprints.FirstOrDefault(s => s.TaskIds.Contains(repairId)) : null;
            cards.Add(new(bug.Id, bug.Id, "bug", linked.Length == 1 ? linked[0].Title : bug.Title, FactoryDiagnostics.Clip(bug.Description), column,
                linked.Length > 0 ? "Owner" : bug.ReportedBy switch { AgentRole.Qa => "QA", null => "Host", var reporter => reporter.ToString()! },
                sprint?.Id ?? bug.CreatedInSprintId, resolved, null, null, [], [],
                bug.SourceRepairTaskId is { } repair ? [bug.TaskId, repair] : [bug.TaskId], linked.Select(s => s.Id).ToArray(),
                Usage: mergedBugIds[bug.Id].Select(id => bugUsage.GetValueOrDefault(id)).OfType<UsageTotals>()
                    .Aggregate(bugUsage.GetValueOrDefault(bug.Id), (sum, entry) => (sum ?? new()).Add(entry)),
                StartTask: bug.StartTask, EndTask: bug.EndTask, SessionStart: bug.SessionStart, SessionEnd: bug.SessionEnd,
                Comments: BugComments(bug)));
        }
        foreach (var submission in submissions.Where(s => !represented.Contains(s.Id)))
        {
            var saved = decisions.GetValueOrDefault(submission.Id);
            var closed = submission.Done || submission.Outcome is FeedbackOutcome.AlreadyDone or FeedbackOutcome.NotRelevant;
            var column = closed ? "closed" : submission.Outcome == FeedbackOutcome.Accepted
                ? submission.TaskIds.Select(id => Column(StatusOf(id), PhaseOf(id))).Where(c => c != "closed").OrderByDescending(ActiveRank).FirstOrDefault() ?? "todo"
                : "todo";
            var note = submission.Outcome switch
            {
                FeedbackOutcome.Accepted => submission.Done ? null : "Przyjęte do realizacji",
                FeedbackOutcome.AlreadyDone => "Już zrealizowane wcześniej",
                FeedbackOutcome.NotRelevant => "Nie zakwalifikowano do realizacji",
                FeedbackOutcome.NeedsClarification => submission.AwaitingReply ? "Wymaga wyjaśnienia" : "Odpowiedź oczekuje na analizę",
                _ => "Oczekuje na analizę"
            };
            cards.Add(new($"owner-{submission.Id}", $"OWNER-{submission.Id[..8].ToUpperInvariant()}", submission.Kind, submission.Title, null, column,
                "Owner", sprints.FirstOrDefault(s => s.TaskIds.Any(submission.TaskIds.Contains))?.Id ?? saved.Receipt?.SprintId,
                submission.Done, note, null, [], [], submission.TaskIds, [submission.Id]));
        }
        cards = cards.Select(card =>
        {
            var replies = entries.Where(item => item.ReplyTo == card.Id || mergedBugIds[card.Id].Contains(item.ReplyTo)
                    || card.SubmissionIds.Any(id => item.ReplyTo == "owner-" + id))
                .OrderBy(item => item.CreatedAt).ToArray();
            var last = replies.LastOrDefault();
            var latestDecision = last is null ? null : decisions.GetValueOrDefault(last.Id).Decision;
            var discussion = replies.SelectMany(item =>
            {
                var response = decisions.GetValueOrDefault(item.Id).Decision;
                var owner = new BoardComment(item.Id, item.CreatedAt, "Owner", "comment", item.Description, null);
                return response?.Outcome == FeedbackOutcome.NeedsClarification
                    ? new[] { owner, new BoardComment("question-" + item.Id, null, "Architect", "question", response.Reason, null) }
                    : new[] { owner };
            });
            return card with { Comments = (card.Comments ?? []).Concat(discussion).OrderBy(comment => comment.At).ToArray(),
                NeedsReply = latestDecision?.Outcome == FeedbackOutcome.NeedsClarification };
        }).ToList();
        return new(cards, Count("task"), Count("bug"), submissions, needs);

        WorkStatus StatusOf(string id) => id == "deployment" ? state.Deployment.Status : tasksById.GetValueOrDefault(id)?.Status ?? WorkStatus.Pending;
        WorkPhase? PhaseOf(string id) => id == "deployment" ? state.Deployment.Execution.Phase : tasksById.GetValueOrDefault(id)?.Execution.Phase;
        BoardCounts Count(string kind)
        {
            var matching = cards.Where(card => card.Kind == kind).ToArray();
            return new(matching.Count(card => card.Column != "closed"), matching.Length, matching.Count(card => card.Completed));
        }
    }

    private static string Column(WorkStatus status, WorkPhase? phase) => status switch
    {
        WorkStatus.Done => "closed",
        WorkStatus.Running => phase switch { WorkPhase.ReadyToTest => "readyToTest", WorkPhase.Testing => "testing", _ => "inProgress" },
        _ => "todo"
    };

    private static int ActiveRank(string column) => column switch { "testing" => 3, "readyToTest" => 2, "inProgress" => 1, _ => 0 };

    private static IReadOnlyList<BoardComment> TaskComments(WorkItem task)
    {
        var comments = task.Comments.Select(ToBoardComment).ToList();
        foreach (var feedback in task.RevisionFeedback.Distinct(StringComparer.Ordinal))
        {
            var author = feedback.StartsWith("Reviewer: ", StringComparison.Ordinal) ? "Reviewer"
                : feedback.StartsWith("QA: ", StringComparison.Ordinal) ? "Qa" : null;
            if (author is null) continue;
            var body = feedback[(feedback.IndexOf(':') + 1)..].Trim();
            if (comments.Any(comment => comment.Author.Equals(author, StringComparison.OrdinalIgnoreCase) && comment.Body == body)) continue;
            comments.Insert(0, new($"legacy-{comments.Count}", null, author, "changesRequested", body, null));
        }
        return comments;
    }

    private static IReadOnlyList<BoardComment> BugComments(BugTicket bug)
    {
        var comments = bug.Comments.Select(ToBoardComment).ToList();
        if (bug.ReportedBy is AgentRole.Qa or AgentRole.Reviewer && !bug.Comments.Any(c => c.Author == bug.ReportedBy && c.Body == bug.Description))
            comments.Insert(0, new("original-report", bug.CreatedAt, bug.ReportedBy.ToString()!, "changesRequested", FactoryDiagnostics.Clip(bug.Description)!, bug.ReportedAtAttempt));
        return comments;
    }

    private static BoardComment ToBoardComment(TicketComment comment) => new(comment.Id, comment.At, comment.Author?.ToString() ?? "Host",
        comment.Kind, FactoryDiagnostics.Clip(comment.Body) ?? "", comment.Attempt);
}

internal sealed record BoardCard(string Id, string Number, string Kind, string Title, string? Description, string Column, string Author,
    string? SprintId, bool Completed, string? Note, string? Error, IReadOnlyList<string> AcceptanceCriteria, IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> RelatedIds, IReadOnlyList<string> SubmissionIds, CodeQualityReference? CodeQuality = null, UsageTotals? Usage = null,
    DateTimeOffset? StartTask = null, DateTimeOffset? EndTask = null, DateTimeOffset? SessionStart = null, DateTimeOffset? SessionEnd = null,
    IReadOnlyList<BoardComment>? Comments = null, bool NeedsReply = false, TaskTiming? Timing = null);
internal sealed record BoardComment(string Id, DateTimeOffset? At, string Author, string Kind, string Body, int? Attempt);
internal sealed record BoardCounts(int Open, int Total, int Completed);
internal sealed record BoardView(IReadOnlyList<BoardCard> Cards, BoardCounts Tasks, BoardCounts Bugs, IReadOnlyList<BoardSubmission> Submissions,
    IReadOnlyList<ProjectNeed> Needs);
internal sealed record ProjectNeed(string Id, string Description, DateTimeOffset CreatedAt, FeedbackOutcome? Outcome, string? Reason,
    IReadOnlyList<string> TaskIds, string? Analysis);
internal sealed record BoardSubmission(string Id, string Kind, string Title, string Description, DateTimeOffset CreatedAt, bool HasScreenshot,
    FeedbackOutcome? Outcome, string? Reason, IReadOnlyList<string> TaskIds, bool Done, bool AwaitingReply);
