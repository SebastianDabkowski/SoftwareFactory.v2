using SoftwareFactory.Core;

internal static class ProjectNeedChecks
{
    public static void Run(FactoryStore store)
    {
        static void Check(bool ok, string error)
        {
            if (!ok) throw new InvalidOperationException(error);
        }

        const string name = "needs-test";
        var state = store.CreateProject(name, "Existing application");
        state.Status = ProjectStatus.Planned;
        state.Plan = new FactoryPlan { Tasks = [new WorkItem { Id = "task-101", Title = "Original" }] };
        store.Save(state);
        var inbox = new FeedbackInbox(store);
        var usage = new Dictionary<string, UsageTotals>();
        BoardView Board() => ProjectBoard.Build(state, inbox.Submissions(state), usage, usage);
        int starts = 0;
        void Scan() => ProjectNeeds.TrySchedule(store, name, () => { starts++; return true; });
        inbox.Submit(name, "need", null, "Manual feedback", null, null);
        Scan();
        Check(starts == 0, "A Markdown note alone must not trigger paid execution.");

        using (store.LockProject(name))
        {
            var request = ProjectNeeds.Submit(store, name, "  Need one\r\nnew feature.  ");
            Check(request.Description == "Need one\nnew feature.", "Need description was lost.");
            Check(ProjectNeeds.Submit(store, name, request.Description).Id == request.Id, "Same pending need must be idempotent.");
            ProjectNeeds.Submit(store, name, "Second need");
            Scan();
            Check(starts == 0, "Do not interrupt an active sprint.");
        }
        var board = Board();
        Check(board.Needs.Count == 3 && board.Needs.All(n => n.Outcome is null && n.TaskIds.Count == 0)
            && board.Cards.Single().Id == "task-101" && board.Submissions.Count == 0 && ProjectBoard.Progress(store, state).Total == 1,
            "Pending needs must not become cards or inflate project totals.");

        state.Status = ProjectStatus.Blocked;
        store.Save(state);
        Scan();
        state.Status = ProjectStatus.Completed;
        state.Runtime.Status = RuntimeStatus.Running;
        store.Save(state);
        Scan();
        Check(starts == 0, "Never bypass an operator block or automatically stop Dev.");
        state.Runtime.Status = RuntimeStatus.Stopped;
        store.Save(state);
        ProjectNeeds.TrySchedule(store, name, () => false);
        Scan();
        Scan();
        Check(starts == 1, "A full queue must defer the whole batch and reserve it only once.");

        var accepted = ProjectNeeds.Submit(store, name, "Additional requirement");
        var receipt = inbox.Capture(state)!;
        var note = receipt.Notes.Single(n => n.Submission?.Id == accepted.Id);
        receipt.Decisions.Add(new() { NoteId = note.Id, Outcome = FeedbackOutcome.Accepted, Reason = "Planned", TaskIds = ["task-101"] });
        receipt.NeedDecisions = [new(note.Id, FeedbackOutcome.Accepted, "Approved", "Scope", "New requirement", "Criterion")];
        receipt.Analysis = "Reviewed";
        state.Feedback.Receipts.Add(receipt);
        store.Save(state);
        Scan();
        Check(starts == 1, "A running sprint already committed this need.");
        var analyzed = Board().Needs.Single(n => n.Id == accepted.Id);
        Check(analyzed is { Outcome: FeedbackOutcome.Accepted, Reason: "BA — Approved\nArchitekt — Planned", Analysis: "Reviewed" }
            && analyzed.TaskIds.SequenceEqual(["task-101"]), "Owner must see the decision and task links.");
    }
}
