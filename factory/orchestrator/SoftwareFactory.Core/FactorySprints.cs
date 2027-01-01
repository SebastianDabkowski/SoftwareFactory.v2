namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    private async Task<ProjectState> RunSprintsAsync(string project, bool retryInterrupted, EventJournal journal,
        CancellationToken ct, bool automaticDeploymentRecovery)
    {
        var state = store.Load(project);
        if (state.Plan!.Tasks.Any(t => t.Status == WorkStatus.Running) || state.Sprints.Any(s => s.Status == SprintStatus.Running))
        {
            var safe = await InterruptedRunRecovery.MarkAsync(store, state, journal);
            state.AutoResumePending = false; // This process owns any requested retry.
            store.Save(state);
            if (!retryInterrupted) throw new InvalidOperationException("An interrupted sprint requires explicit --retry-failed.");
            if (!safe) return state; // Never replay an unsafe or conflicting workspace.
        }
        if (DeploymentRegressionRecovery.TryRoute(store, state) is { } recoveredRegression)
        {
            state.Error = recoveredRegression.Summary;
            store.Save(state);
            await journal.AppendAsync("deployment.regression.routed", "deployment", "orchestrator", recoveredRegression);
        }
        // A known Docker block on an existing QA checkpoint can resume after the host probe;
        // no other infrastructure error or interrupted task gets implicit retry authorization.
        var authorizedRetries = state.Plan.Tasks.Where(t => retryInterrupted
                ? t.Status == WorkStatus.Failed && !SprintPlanner.IsQualityFailure(t)
                : HasQaDockerResumeCheckpoint(project, t))
            .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var authorizedDeploymentRetry = retryInterrupted && state.Deployment.Status == WorkStatus.Failed;
        var maxSprints = automaticDeploymentRecovery ? 1 : options.MaxSprints;
        var progressByTask = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskProgress>(StringComparer.OrdinalIgnoreCase);
        for (var cycle = 0; maxSprints is null || cycle < maxSprints.Value; cycle++)
        {
            ct.ThrowIfCancellationRequested();
            state = store.Load(project);
            var tracker = new BugTracker(store, journal);
            await tracker.ImportFailedQaAsync(state); // includes historical Reviewer rejections too
            if (state.Bugs.Any(b => b.Status != BugStatus.Resolved && b.TaskId != "deployment" && !state.Plan!.Tasks.Any(t => t.Id == b.TaskId)))
            {
                state.Status = ProjectStatus.Blocked;
                state.Error = "An open bug refers to an unknown task; inspect the backlog before continuing.";
                store.Save(state);
                return state;
            }
            var unsafeTasks = state.Plan!.Tasks.Where(t => t.Status == WorkStatus.Failed && !SprintPlanner.IsQualityFailure(t)
                && !authorizedRetries.Contains(t.Id)).ToList();
            if (unsafeTasks.Count > 0)
            {
                state.Status = ProjectStatus.Blocked;
                state.Error = "Blocked, infrastructure or interrupted tasks require operator review and --retry-failed: " + string.Join(", ", unsafeTasks.Select(t => t.Id));
                store.Save(state);
                return state;
            }
            if (state.Deployment.Status == WorkStatus.Failed && !SprintPlanner.IsDeploymentQualityFailure(state.Deployment)
                && !authorizedDeploymentRetry)
                throw new InvalidOperationException("Deployment infrastructure/interruption requires explicit --retry-failed.");
            if (!await CheckKnownQaDockerBlockAsync(state, state.Plan.Tasks.Where(t => authorizedRetries.Contains(t.Id)), journal, ct))
                return state;
            if (!automaticDeploymentRecovery && state.Plan.Tasks.Any(t => t.Status != WorkStatus.Done && HasFrontend(t))
                && !await EnsureDesignAsync(state, journal, retryInterrupted, ct)) return state;

            // Late tickets against an accepted task reopen that task, not unrelated completed work.
            foreach (var task in state.Plan.Tasks.Where(t => t.Status == WorkStatus.Done
                && state.Bugs.Any(b => b.TaskId == t.Id && b.Status != BugStatus.Resolved)))
            {
                task.Status = WorkStatus.Pending;
                task.Error = "Outstanding bug tickets require revalidation of this accepted increment.";
            }
            if (state.Deployment.Status == WorkStatus.Done && state.Bugs.Any(b => b.TaskId == "deployment" && b.Status != BugStatus.Resolved))
                state.Deployment.Status = WorkStatus.Pending;
            // This work already has a plan and an implementation. Resume its QA before asking
            // Architect to select new work; unrelated tasks could otherwise delay or conflict with it.
            var done = state.Plan.Tasks.Where(t => t.Status == WorkStatus.Done).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            // A Self Fix application finding requires a technical decision before the developer
            // can repair the existing task. It must not be reduced to a QA-only checkpoint retry.
            var readyRepairs = state.Plan.Tasks.Where(t => t.DependsOn.All(done.Contains)
                    && (SelfFixAssignment(t) is not null || authorizedRetries.Contains(t.Id)
                        && (QaPreviewPolicy.CanVerifyIntegrations(store, state, t)
                            || DeveloperHandoff.CanRequestVerification(store, project, t))))
                .Take(options.MaxTasksPerSprint).Select(t => t.Id).ToList();
            var readyQa = state.Plan.Tasks.Where(t => authorizedRetries.Contains(t.Id) && t.DependsOn.All(done.Contains)
                    && (HasQaDockerResumeCheckpoint(project, t) || QaPreviewPolicy.CanRecheck(store, project, t)
                        || ReviewCheckpoint.LegacyQaFailure(store, project, t)
                        || (t.FailureKind == FailureKind.Infrastructure && t.Execution.Checkpoint is { } point
                            && point.Attempt == t.Attempts && point.Workspace == t.ReworkWorkspace
                            && PiAgentRunner.IsTransientTransportError(t.Error ?? ""))))
                .Take(options.MaxTasksPerSprint).Select(t => t.Id).ToList();
            var readyInterrupted = state.Plan.Tasks.Where(t => authorizedRetries.Contains(t.Id) && t.FailureKind == FailureKind.Interrupted
                    && t.DependsOn.All(done.Contains)).Take(options.MaxTasksPerSprint).Select(t => t.Id).ToList();
            var (proposal, feedbackId) = automaticDeploymentRecovery
                ? (new SprintProposal
                {
                    Goal = "Zweryfikuj poprawkę wdrożenia i powtórz bramki wydania.",
                    DemoSteps = ["Sprawdź gotowość usług z planu i uruchomienie zaakceptowanej aplikacji."]
                }, null)
                : readyRepairs.Count > 0
                ? (new SprintProposal
                {
                    TaskIds = readyRepairs,
                    Goal = $"Weryfikacja i naprawa po decyzji Architekta dla {string.Join(", ", readyRepairs)}.",
                    DemoSteps = ["Odtwórz zgłoszone błędy i sprawdź kryteria akceptacji po poprawce."]
                }, null)
                : readyQa.Count > 0
                ? (new SprintProposal
                {
                    TaskIds = readyQa,
                    Goal = $"Wznowienie QA po usunięciu blokady środowiska dla {string.Join(", ", readyQa)}.",
                    DemoSteps = ["Powtórz zablokowane testy i zweryfikuj kryteria akceptacji zadań."]
                }, null)
                : readyInterrupted.Count > 0
                ? (new SprintProposal
                {
                    TaskIds = readyInterrupted,
                    Goal = $"Wznowienie przerwanej pracy: {string.Join(", ", readyInterrupted)}.",
                    DemoSteps = ["Kontynuuj zachowane zmiany i ponów wymagane testy oraz ocenę."]
                }, null)
                : await RefineSprintAsync(state, journal, ct);
            var selected = proposal.TaskIds;
            if (selected.Count == 0 && state.Plan.Tasks.Any(t => t.Status != WorkStatus.Done))
            {
                state.Status = ProjectStatus.Blocked;
                state.Error = "No dependency-ready tasks can enter the next sprint.";
                store.Save(state);
                return state;
            }
            // Refinement may have added the project's first frontend task from owner feedback.
            if (state.Plan.Tasks.Any(t => selected.Contains(t.Id) && HasFrontend(t))
                && !await EnsureDesignAsync(state, journal, retryInterrupted, ct)) return state;
            // These shortcuts have no sprint refinement. Keep the saved work and ask the
            // Architect for the resume decision that refinement would otherwise provide.
            if (automaticDeploymentRecovery || readyRepairs.Count == 0 && (readyQa.Count > 0 || readyInterrupted.Count > 0))
                await ApproveScheduledRecoveryAsync(state, selected, automaticDeploymentRecovery, journal, ct);
            else
                await ApproveSelfFixRepairsAsync(state, state.Plan.Tasks.Where(t => selected.Contains(t.Id)), journal, ct);
            var sprint = SprintPlanner.Begin(state, selected);
            sprint.AutomaticDeploymentRecovery = automaticDeploymentRecovery;
            sprint.Goal = proposal.Goal;
            sprint.Name = SprintNames.Display(state, sprint, proposal.Name);
            sprint.DemoSteps = proposal.DemoSteps;
            sprint.FeedbackIds = state.Feedback.Receipts.Where(r => r.Decisions.Any(d => d.Outcome == FeedbackOutcome.Accepted
                    && d.TaskIds.Any(selected.Contains))).Select(r => r.Id)
                .Concat(feedbackId is null ? [] : new[] { feedbackId }).Distinct().ToList();
            if (feedbackId is not null) state.Feedback.Receipts.Single(r => r.Id == feedbackId).SprintId = sprint.Id;
            journal.SprintId = sprint.Id;
            state.Status = ProjectStatus.Running;
            state.Error = null;
            store.Save(state);
            await journal.AppendAsync("sprint.started", "sprint", "orchestrator", sprint);
            onActivity?.Invoke($"=== {sprint.Id} — {sprint.Name} ({sprint.Kind}): {string.Join(", ", selected)} ===");
            var phase = "implementation";
            try
            {
                // Selected failures are known quality failures, an authorized retry, or a saved
                // QA candidate whose Docker preflight passed above.
                state = await RunInternalAsync(project, true, true, false, ct, selected, progressByTask);
                sprint = state.Sprints.Single(s => s.Id == sprint.Id);
                if (state.Status == ProjectStatus.Completed)
                {
                    phase = "deployment";
                    await PrepareDeploymentAsync(state,
                        authorizedDeploymentRetry || SprintPlanner.IsDeploymentQualityFailure(state.Deployment), journal, ct);
                    state.Status = ProjectStatus.Completed;
                    state.Error = null;
                    SprintPlanner.Finish(state, sprint, SprintStatus.Completed, "MVP, final regression and local deployment preparation accepted.");
                    store.Save(state);
                    await ArchiveReleaseAsync(state, sprint, journal, ct);
                    await journal.AppendAsync("sprint.completed", "sprint", "orchestrator", sprint);
                    journal.SprintId = null;
                    if (!automaticDeploymentRecovery && new FeedbackInbox(store).HasUnread(state)) continue; // notes appended while agents worked enter the next sprint immediately
                    try
                    {
                        var reportPath = CompletionReport.Write(store, state);
                        onActivity?.Invoke($"Raport końcowy HTML: {reportPath}");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        // A report-file problem does not invalidate an already accepted delivery.
                        onActivity?.Invoke($"Nie zapisano raportu HTML: {ex.Message} | ponów: factory report {project}");
                    }
                    return state;
                }
                // Automatic correction sprints must not replenish the same task's stall budget.
                var stallLimit = Math.Max(3, options.MaxAttempts);
                var stalled = state.Plan!.Tasks.Where(t => selected.Contains(t.Id) && t.Status == WorkStatus.Failed
                    && SprintPlanner.IsQualityFailure(t) && progressByTask.TryGetValue(t.Id, out var progress)
                    && progress.Stalls >= stallLimit).Select(t => t.Id).ToArray();
                if (state.Status == ProjectStatus.Planned)
                {
                    SprintPlanner.Finish(state, sprint, SprintStatus.Completed, "Selected MVP increment accepted; remaining tasks enter the next sprint.");
                }
                else if (stalled.Length > 0 || state.Plan.Tasks.Any(t => selected.Contains(t.Id) && t.Status == WorkStatus.Failed && !SprintPlanner.IsQualityFailure(t)))
                {
                    if (stalled.Length > 0)
                        state.Error = $"No measurable progress after {stallLimit} consecutive attempts: {string.Join(", ", stalled)}. Inspect the recorded feedback before retrying.";
                    SprintPlanner.Finish(state, sprint, SprintStatus.Blocked, state.Error ?? "Infrastructure failure; no automatic replay.");
                    store.Save(state);
                    await journal.AppendAsync("sprint.blocked", "sprint", "orchestrator", sprint);
                    journal.SprintId = null;
                    return state;
                }
                else
                {
                    SprintPlanner.Finish(state, sprint, SprintStatus.NeedsRework, "Quality defects remain; open bugs and unfinished MVP work move to the next sprint.");
                }
                store.Save(state);
                if (sprint.Status == SprintStatus.Completed)
                    await ArchiveReleaseAsync(state, sprint, journal, ct);
                await journal.AppendAsync(sprint.Status == SprintStatus.Completed ? "sprint.completed" : "sprint.needsrework", "sprint", "orchestrator", sprint);
            }
            catch (RevisionRequiredException ex)
            {
                state = store.Load(project);
                sprint = state.Sprints.Single(s => s.Id == sprint.Id);
                if (phase == "implementation")
                {
                    // Per-task rejections are already handled inside RunInternalAsync. An escaping
                    // quality failure here is the final regression after accepted tasks.
                    try
                    {
                        var repair = SprintPlanner.AddRegressionRepair(state, ex.Message);
                        await new BugTracker(store, journal).ReportAsync(state, repair, null, ex.Message);
                    }
                    catch (Exception repairError)
                    {
                        // Even if a hard plan/safety limit prevents automatic repair, preserve the
                        // actionable regression report; its unassigned task link blocks future replay.
                        await new BugTracker(store, journal).ReportAsync(state,
                            new WorkItem { Id = "final-verification", Title = "Koncowa regresja — wymagana interwencja operatora" }, null, ex.Message);
                        SprintPlanner.Finish(state, sprint, SprintStatus.Blocked, repairError.Message);
                        state.Status = ProjectStatus.Blocked;
                        state.Error = repairError.Message;
                        store.Save(state);
                        await journal.AppendAsync("sprint.blocked", "sprint", "orchestrator", sprint);
                        throw;
                    }
                }
                var launchRepair = phase == "deployment" ? DeploymentRegressionRecovery.TryRoute(store, state) : null;
                var summary = phase == "implementation" ? "Final regression failed; a dedicated repair task and bug enter the next sprint."
                    : "Deployment quality gate rejected the result; its bug enters the next correction sprint.";
                SprintPlanner.Finish(state, sprint, SprintStatus.NeedsRework, launchRepair?.Summary ?? summary);
                state.Status = ProjectStatus.Blocked;
                state.Error = launchRepair?.Summary ?? ex.Message;
                store.Save(state);
                if (launchRepair is not null)
                    await journal.AppendAsync("deployment.regression.routed", "deployment", "orchestrator", launchRepair);
                await journal.AppendAsync("sprint.needsrework", "sprint", "orchestrator", sprint);
                if (launchRepair is not null) continue;
                if (phase == "deployment" && ex.ReportedBy == AgentRole.Reviewer
                    && state.Deployment.IdenticalReviewRejections >= 2)
                {
                    state.Error = "Reviewer dwukrotnie odrzucił tę samą wersję plików i planu wdrożenia. Zachowano poprawki. "
                        + "Przed wznowieniem uzupełnij brakujące dowody lub popraw skrypty. " + ex.Message;
                    store.Save(state);
                    await journal.AppendAsync("deployment.repeated_review.stopped", "deployment", "orchestrator",
                        new { state.Deployment.IdenticalReviewRejections, state.Deployment.RejectedCandidateHash, state.Deployment.ReworkWorkspace });
                    return state;
                }
                if (phase == "deployment" && state.Bugs.Any(b => BugTracker.IsRepeatedDeploymentFailure(b, ex.Message)))
                {
                    state.Error = "Powtarzający się błąd wdrożenia nie został usunięty. Sprawdź istniejący błąd oraz decyzję architekta przed wznowieniem.";
                    store.Save(state);
                    await journal.AppendAsync("deployment.repeated_failure.stopped", "deployment", "orchestrator", new { error = ex.Message });
                    return state;
                }
            }
            catch (Exception ex)
            {
                state = store.Load(project);
                sprint = state.Sprints.Single(s => s.Id == sprint.Id);
                var routed = phase == "deployment" && ex is AgentBlockedException { Role: AgentRole.Deployer }
                    ? DeploymentRegressionRecovery.TryRoute(store, state) : null;
                state.Status = ProjectStatus.Blocked;
                state.Error = routed?.Summary ?? ex.Message;
                SprintPlanner.Finish(state, sprint, routed is not null ? SprintStatus.NeedsRework
                    : ex is OperationCanceledException ? SprintStatus.Interrupted : SprintStatus.Blocked, state.Error);
                store.Save(state);
                if (routed is null)
                {
                    await journal.AppendAsync("sprint.blocked", "sprint", "orchestrator", sprint);
                    throw;
                }
                await journal.AppendAsync("deployment.regression.routed", "deployment", "orchestrator", routed);
                await journal.AppendAsync("sprint.needsrework", "sprint", "orchestrator", sprint);
            }
            finally
            {
                await CompleteSprintFitnessAsync(project, sprint.Id, journal, ct);
                journal.SprintId = null;
                onActivity?.Invoke($"Raport sprintu: docs/summary-sprint{sprint.Number}.md | wersja {sprint.Report?.Version.Version ?? "brak"}");
            }
        }
        state = store.Load(project);
        state.Status = ProjectStatus.Blocked;
        state.Error = automaticDeploymentRecovery
            ? "Self Fix used its single deployment recovery sprint. Review the deployment failure before authorizing another run."
            : $"{DeploymentSelfFix.SprintLimitPrefix}{maxSprints} per start). Remaining work is preserved. Inspect sprints/bugs, then start again to authorize another bounded run.";
        store.Save(state);
        await journal.AppendAsync("sprint.limit_reached", "sprint", "orchestrator", new { maxSprints, options.MaxTasksPerSprint });
        return state;
    }
}
