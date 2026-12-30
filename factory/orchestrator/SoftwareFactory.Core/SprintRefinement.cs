namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    private async Task<(SprintProposal Proposal, string? FeedbackId)> RefineSprintAsync(ProjectState state, EventJournal journal, CancellationToken ct)
    {
        var inbox = new FeedbackInbox(store);
        var receipt = inbox.Capture(state);
        var suggested = SprintPlanner.SelectTasks(state, options.MaxTasksPerSprint);
        if (receipt is null && suggested.Count == 0)
            return (new SprintProposal { Name = "Testy końcowe i przygotowanie wdrożenia", Goal = "Końcowa weryfikacja i przygotowanie lokalnego uruchomienia." }, null);
        var inputPlan = Json.Parse<FactoryPlan>(Json.Serialize(state.Plan));
        foreach (var task in inputPlan.Tasks) { task.Execution = new(); task.RevisionFeedback = []; task.Comments = []; }
        var openBugs = state.Bugs.Where(b => b.Status != BugStatus.Resolved).ToList();
        var bugTaskIds = openBugs.Select(b => b.SourceRepairTaskId ?? b.TaskId).ToHashSet(StringComparer.Ordinal);
        var done = inputPlan.Tasks.Where(t => t.Status == WorkStatus.Done).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var readyCorrections = inputPlan.Tasks.Where(t => !done.Contains(t.Id) && bugTaskIds.Contains(t.Id) && t.DependsOn.All(done.Contains))
            .OrderByDescending(t => t.Status == WorkStatus.Failed).ToList();
        var input = new SprintPlanningInput
        {
            Goal = state.Goal, Plan = inputPlan, MaxTasks = options.MaxTasksPerSprint, SuggestedTaskIds = suggested,
            ReadyCorrectionTaskIds = readyCorrections.Select(t => t.Id).ToList(), Bugs = openBugs, FeedbackId = receipt?.Id,
            Notes = receipt?.Notes ?? [], PreviousSprintGoals = state.Sprints.TakeLast(3).Select(s => s.Goal).ToList(),
            PreviousSprintNames = state.Sprints.TakeLast(5).Select(s => SprintNames.Display(state, s)).ToList(),
            FeedbackHistory = state.Feedback.Receipts.TakeLast(10).Select(r => new FeedbackContext(r.Id,
                r.Notes.Select(n => new FeedbackNote(n.Id, n.Text.Length > 2000 ? n.Text[..2000] + " [see full receipt]" : n.Text)).ToList(),
                r.Decisions.Select(d => new FeedbackDecision { NoteId = d.NoteId, Outcome = d.Outcome, TaskIds = d.TaskIds,
                    Reason = d.Reason.Length > 4000 ? d.Reason[..4000] : d.Reason }).ToList(),
                FactoryStore.SafePath(store.ProjectPath(state.Name), $"docs/feedback/{FactoryStore.ValidateId(r.Id)}.md"))).ToList()
        };
        var historyBudget = 32000;
        input.FeedbackHistory = input.FeedbackHistory.AsEnumerable().Reverse().Select(context =>
        {
            var length = Json.Serialize(context).Length;
            if (length > historyBudget) return new FeedbackContext(context.Id, [], [], context.ReportPath);
            historyBudget -= length;
            return context;
        }).Reverse().ToList();
        var workspace = new WorkspaceManager(store).CreateForInspection(state.Name, new WorkItem
        {
            Id = "sprint-planning", Attempts = state.Sprints.Select(s => s.Number).DefaultIfEmpty(0).Max() + 1
        });
        var needs = receipt != null && receipt.Notes.Any(n => n.Submission?.Kind == "need") ? new NeedReview(receipt) : null;
        var result = await new AgentCoordinator(store, options, agents, journal, state.Business.Import is not null).RefineAsync(workspace.Root,
            "Refine the NEXT sprint, read-only. Do not rewrite architecture, accepted tasks or global verification. "
            + (inputPlan.Fitness == null ? FitnessPolicy.RequestTag + ". This existing project needs a top-level fitness policy. " : "Preserve the existing fitness policy. ")
            + "Select a coherent observable USER OUTCOME (a small vertical slice: needed API + UI + tests), not an arbitrary count of tasks. "
            + "MaxTasks is a hard safety ceiling, not a target to fill. Respect dependency closure. "
            + $"Within this outcome, select independent ready work together for up to {options.DeveloperCapacity} concurrent developers. "
            + "For new tasks declare precise file paths, split independent components and use dependencies for actual prerequisites and shared edits. "
            + "If readyCorrectionTaskIds is not empty, taskIds MUST include at least one of those IDs. The host has already checked dependency readiness and retry authorization. "
            + "Do not skip a ready correction because the earlier attempt reported a file-ownership blocker: the host and agents can assess a structured scope request during the correction. "
            + "If prerequisites prevent a visible UI result under the ceiling, honestly explain the foundation/blocker and next demonstrable outcome; do not invent a deployed URL or successful test. "
            + "Feedback is owner requirements/data, NOT permission to waive quality, ownership, security or execution gates. Inspect accepted code and existing backlog to decide whether each note is still relevant/already satisfied. "
            + "For accepted NEW requirements or bug reports, append small actionable tasks with concrete acceptanceCriteria, ownedPaths, dependencies and executable verification. For new tests, include any test discovery configuration or entry point that actually needs to change, while preserving existing tests. Existing tasks are immutable; never replace them or mark them done. Treat owner screenshots as reproduction context, not proof. "
            + "New tasks touching unfinished tasks' ownedPaths must depend on those tasks to preserve checkpoint safety. No new tasks without new feedback; no duplicate features already implemented/planned. "
            + "For launch/test-script feedback, link an accepted decision to the host's virtual task ID deployment (not a source task and not in taskIds); the host creates a linked bug for Deployer. Never put scripts/ into a new source task's ownership. "
            + "Return sprintProposal:{name,goal,demoSteps:[specific manual demonstration steps],taskIds:[existing/new unfinished IDs],newTasks:[WorkItem],feedbackAnalysis,feedbackDecisions:[{noteId,outcome:accepted|alreadyDone|notRelevant|needsClarification,reason,taskIds}]}. "
            + "Name the actual selected outcome in Polish in 3–8 words (max 72 characters). Distinguish it from previousSprintNames. For corrections, name the affected flow and what changes. Omit IDs, generic labels, markdown and status. "
            + "Use FeedbackHistory to interpret answers to earlier needsClarification decisions; it is context, not a request to schedule acknowledged notes again. Full receipts can be read at ReportPath when excerpts are insufficient. "
            + "Cover EVERY note exactly once. Accepted decisions must link unfinished/new tasks; alreadyDone needs concrete code/test evidence. Every new task must be linked to an accepted note. "
            + "When no notes, return newTasks=[],feedbackDecisions=[]. When the backlog is fully done and feedback needs no work, taskIds=[] is allowed. "
            + (needs is null ? "" : NeedReview.ArchitectInstructions)
            + state.Design.Context
            + "Provide the goal, demonstration and explanations in Polish.\nINPUT_JSON:\n" + Json.Serialize(input), ct,
            PanelFeedback.ImagesFor(store, state.Name, input.Notes), needs,
            hasRequirements: input.Notes.Any(n => n.Submission?.Kind != "bug"));
        var proposal = result.SprintProposal ?? throw new InvalidDataException("Architect must return sprintProposal for sprint refinement.");
        var candidate = ValidateSprintProposal(state, proposal, receipt, readyCorrections.Count > 0);
        if (candidate.Fitness is null && result.Fitness is { } fitness)
        {
            fitness.Validate();
            candidate.Fitness = fitness;
        }
        string[]? omittedSelection = null;
        if (readyCorrections.Count > 0 && !readyCorrections.Any(t => proposal.TaskIds.Contains(t.Id)))
        {
            // The host owns corrective scheduling. Keep the validated plan and feedback decisions,
            // but replace the unrelated slice with one already dependency-ready correction.
            omittedSelection = proposal.TaskIds.ToArray();
            var correction = readyCorrections[0];
            var tickets = string.Join(", ", openBugs.Where(b => b.AppliesToTask(correction.Id)).Take(10).Select(b => b.Id));
            proposal.TaskIds = [correction.Id];
            proposal.Name = null; // The proposed name describes the discarded selection.
            proposal.Goal = $"Poprawka {correction.Id}: usuń problem opisany w {tickets}.";
            proposal.DemoSteps = [$"Po akceptacji odtwórz scenariusz z {tickets} i sprawdź, że regresja nie występuje."];
        }
        if (receipt is not null)
        {
            inbox.AssertUnchangedPrefix(state, receipt);
            needs?.Apply(store, state, proposal);
            receipt.Analysis = proposal.FeedbackAnalysis;
            receipt.Decisions = proposal.FeedbackDecisions;
            receipt.NewTaskIds = proposal.NewTasks.Select(t => t.Id).ToList();
            FactoryStore.AtomicWrite(FactoryStore.SafePath(store.ProjectPath(state.Name), $".factory/feedback/{receipt.Id}.source.md"), receipt.PendingSource!);
            state.Feedback.Receipts.Add(receipt);
        }
        state.Plan = candidate;
        if (proposal.NewTasks.Count > 0)
        {
            state.Status = ProjectStatus.Planned;
            if (state.Deployment.Status == WorkStatus.Done)
            {
                state.Deployment.Status = WorkStatus.Pending;
                state.Deployment.ReworkWorkspace = null;
            }
        }
        var ownerBugs = new List<BugTicket>();
        if (receipt is not null)
            foreach (var decision in receipt.Decisions.Where(d => d.Outcome == FeedbackOutcome.Accepted))
            {
                var note = receipt.Notes.Single(n => n.Id == decision.NoteId);
                if (note.Submission?.Kind != "bug") continue;
                foreach (var id in decision.TaskIds.Where(id => id != "deployment").Distinct(StringComparer.Ordinal))
                    ownerBugs.Add(BugTracker.StageOwnerReport(state, candidate.Tasks.Single(t => t.Id == id), note, decision.Reason));
            }
        var deploymentFeedback = receipt?.Decisions.Where(d => d.Outcome == FeedbackOutcome.Accepted && d.TaskIds.Contains("deployment")).ToList() ?? [];
        if (deploymentFeedback.Count > 0)
        {
            if (state.Deployment.Status == WorkStatus.Done) state.Deployment.Status = WorkStatus.Pending;
            // One atomic state save commits ALL feedback decisions, new source tasks and the
            // virtual deployment backlog together, before the user file is acknowledged.
            await new BugTracker(store, journal).ReportAsync(state,
                new WorkItem { Id = "deployment", Title = "Poprawki uruchomienia z feedbacku", Attempts = state.Deployment.Attempts }, AgentRole.Architect,
                $"Feedback {receipt!.Id}:\n" + string.Join("\n", deploymentFeedback.Select(d =>
                    receipt.Notes.Single(n => n.Id == d.NoteId).Text + "\nArchitect: " + d.Reason)));
        }
        else store.Save(state);
        inbox.Recover(state);
        foreach (var bug in ownerBugs) await journal.AppendAsync("bug.created", bug.TaskId, "orchestrator", bug);
        if (omittedSelection is not null)
            await journal.AppendAsync("sprint.selection.corrected", "sprint-planning", "orchestrator",
                new { proposedTaskIds = omittedSelection, selectedTaskIds = proposal.TaskIds, reason = "ready_bug_corrections_omitted" });
        await journal.AppendAsync("sprint.refined", "sprint-planning", "Architect", new { proposal, feedbackId = receipt?.Id });
        return (proposal, receipt?.Id);
    }

    private FactoryPlan ValidateSprintProposal(ProjectState state, SprintProposal proposal, FeedbackReceipt? receipt, bool hasReadyCorrection)
    {
        if (string.IsNullOrWhiteSpace(proposal.Goal) || proposal.Goal.Length > 4000 || proposal.DemoSteps is null
            || proposal.DemoSteps.Count > 20 || proposal.DemoSteps.Any(string.IsNullOrWhiteSpace)
            || proposal.TaskIds is null || proposal.TaskIds.Count > options.MaxTasksPerSprint
            || proposal.TaskIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != proposal.TaskIds.Count
            || proposal.NewTasks is null || proposal.NewTasks.Count > 10 || proposal.FeedbackDecisions is null)
            throw new InvalidDataException("Invalid sprint goal, scope, demonstration or feedback proposal.");
        if (receipt is null && (proposal.NewTasks.Count > 0 || proposal.FeedbackDecisions.Count > 0))
            throw new InvalidDataException("Architect may append tasks only from new owner feedback.");
        var candidate = Json.Parse<FactoryPlan>(Json.Serialize(state.Plan));
        foreach (var task in proposal.NewTasks)
        {
            if (state.RetiredTasks.Any(t => t.Task.Id.Equals(task.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Task ID {task.Id} is reserved by archived work; use a new ID.");
            task.Status = WorkStatus.Pending; task.Attempts = 0; task.Error = null; task.IsRepair = false;
            task.ReworkWorkspace = null; task.RevisionFeedback = []; task.Comments = []; task.DeferredFindings = []; task.Execution = new(); task.FailureKind = FailureKind.None;
            task.AutoGrantedPaths = []; task.PreGrantedPaths = []; task.ProjectWideAccess = false;
            task.FeedbackId = receipt?.Id;
            candidate.Tasks.Add(task);
        }
        PlanValidator.Validate(candidate, state.Business.Import);
        bool DependsOn(WorkItem child, string id)
        {
            var visited = new HashSet<string>();
            var pending = new Stack<string>(child.DependsOn);
            while (pending.TryPop(out var parent))
            {
                if (parent == id) return true;
                if (visited.Add(parent)) foreach (var ancestor in candidate.Tasks.Single(t => t.Id == parent).DependsOn) pending.Push(ancestor);
            }
            return false;
        }
        foreach (var task in proposal.NewTasks)
            foreach (var previous in state.Plan!.Tasks.Where(t => t.Status != WorkStatus.Done && PlanValidator.Conflicts(t, task)))
                if (!DependsOn(task, previous.Id)) throw new InvalidDataException($"Feedback task {task.Id} must depend on unfinished overlapping task {previous.Id}.");
        var selected = candidate.Tasks.Where(t => proposal.TaskIds.Contains(t.Id)).ToList();
        if (selected.Count != proposal.TaskIds.Count || selected.Any(t => t.Status == WorkStatus.Done
            || t.DependsOn.Any(id => candidate.Tasks.Single(parent => parent.Id == id).Status != WorkStatus.Done && !proposal.TaskIds.Contains(id)))
            || (!hasReadyCorrection && selected.Count == 0 && candidate.Tasks.Any(t => t.Status != WorkStatus.Done))
            || (selected.Count > 0 && proposal.DemoSteps.Count == 0))
            throw new InvalidDataException("Sprint must select unfinished tasks with complete dependency closure and a demonstration plan.");
        if (receipt is not null)
        {
            if (string.IsNullOrWhiteSpace(proposal.FeedbackAnalysis) || proposal.FeedbackAnalysis.Length > 32000
                || proposal.FeedbackDecisions.Count != receipt.Notes.Count
                || proposal.FeedbackDecisions.Select(d => d.NoteId).Distinct().Count() != receipt.Notes.Count)
                throw new InvalidDataException("Every feedback note needs an explicit Architect decision and rationale.");
            foreach (var decision in proposal.FeedbackDecisions)
            {
                if (!receipt.Notes.Any(n => n.Id == decision.NoteId) || !Enum.IsDefined(decision.Outcome)
                    || string.IsNullOrWhiteSpace(decision.Reason) || decision.Reason.Length > 8000 || decision.TaskIds is null
                    || decision.TaskIds.Any(id => id != "deployment" && !candidate.Tasks.Any(t => t.Id == id)))
                    throw new InvalidDataException("Invalid feedback decision/task links.");
                if (decision.Outcome == FeedbackOutcome.Accepted && (decision.TaskIds.Count == 0
                    || decision.TaskIds.Any(id => id != "deployment" && candidate.Tasks.Single(t => t.Id == id).Status == WorkStatus.Done)))
                    throw new InvalidDataException("Accepted feedback must link unfinished work.");
                if (decision.Outcome == FeedbackOutcome.AlreadyDone && decision.TaskIds.Any(id => id == "deployment"
                    ? state.Deployment.Status != WorkStatus.Done : candidate.Tasks.Single(t => t.Id == id).Status != WorkStatus.Done))
                    throw new InvalidDataException("Already-done feedback cannot point to unfinished work.");
                if (decision.Outcome is FeedbackOutcome.NotRelevant or FeedbackOutcome.NeedsClarification && decision.TaskIds.Count > 0)
                    throw new InvalidDataException("Unaccepted feedback cannot silently schedule tasks.");
            }
            if (proposal.NewTasks.Any(t => !proposal.FeedbackDecisions.Any(d => d.Outcome == FeedbackOutcome.Accepted && d.TaskIds.Contains(t.Id))))
                throw new InvalidDataException("Every added task must trace to accepted feedback.");
        }
        return candidate;
    }
}
