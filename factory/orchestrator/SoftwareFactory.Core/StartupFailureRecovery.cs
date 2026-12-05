namespace SoftwareFactory.Core;

/// <summary>Routes host-observed startup failures to the owner of launch configuration, without pretending source was fixed.</summary>
public static class StartupFailureRecovery
{
    public static bool IsReadinessFailure(ProjectState state, RuntimeLogLine line) =>
        state.Runtime.Status == RuntimeStatus.Failed && line.Service == "supervisor" && line.Stream == "stderr"
        && state.Runtime.Error is { } error && line.Text == "error: " + error
        && state.Deployment.Plan?.Services.Any(s => error == $"Service {s.Name} did not become healthy: {s.HealthUrl}"
            || error.StartsWith($"Service {s.Name} did not become healthy: {s.HealthUrl};", StringComparison.Ordinal)) == true;

    // Caller holds the project lock. Only host-authored supervisor evidence qualifies, never application log text or model guesses.
    public static async Task RecoverAsync(FactoryStore store, ProjectState state, EventJournal journal, ICommandRunner commands, CancellationToken ct)
    {
        if (state.Runtime.Status != RuntimeStatus.Failed || state.Runtime.SessionId is not { } session
            || state.Deployment.Plan is null || state.Deployment.LastRecoveredStartupSession == session) return;
        var lines = RuntimeLogArchive.Recent(store, state.Name, session);
        var anchors = lines.Where(l => IsReadinessFailure(state, l)).ToList();
        if (anchors.Count == 0) return;
        var anchorIds = anchors.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        // Collect CURRENT HTTP/process/cwd evidence before sending another agent into historical-log speculation.
        // This is a short diagnostic, not a replacement for the full deployment acceptance probes.
        var diagnosticPlan = new LocalDeployment
        {
            Verification = state.Deployment.Plan.Verification, LaunchVerification = state.Deployment.Plan.LaunchVerification,
            Postgres = state.Deployment.Plan.Postgres,
            ProbeBootstrap = state.Deployment.Plan.ProbeBootstrap,
            Services = state.Deployment.Plan.Services.Select(s => s with { StartupTimeoutSeconds = Math.Min(5, s.StartupTimeoutSeconds) }).ToList()
        };
        var diagnostic = "Short diagnostic unavailable.";
        try
        {
            var command = ServiceLaunchProbe.Create(diagnosticPlan, store.ProjectPath(state.Name), TimeSpan.Zero);
            await journal.AppendAsync("startup.recovery.probe.started", "deployment", "orchestrator", new { command });
            using var data = new ApplicationDataDirectory();
            await using var postgres = await DockerPostgresLease.StartAsync(diagnosticPlan.Postgres, store.ProjectPath(state.Name), commands, ct);
            var environment = ApplicationDataDirectory.ForProbe(data.Path, postgres, diagnosticPlan.ProbeBootstrap, out var password);
            var result = await commands.RunAsync(command, store.ProjectPath(state.Name), ct, environment);
            if (password is not null) result = result with { Output = result.Output.Replace(password, "[REDACTED]", StringComparison.Ordinal) };
            if (postgres is not null) result = result with { Output = postgres.Redact(result.Output) };
            diagnostic = $"Current host diagnostic exit={result.ExitCode}:\n" + (result.Output.Length > 8000 ? result.Output[^8000..] : result.Output);
            state.Deployment.Execution.Checks.Add(new(command, result.ExitCode, diagnostic, store.ProjectPath(state.Name), DateTimeOffset.UtcNow));
            await journal.AppendAsync("startup.recovery.probe.finished", "deployment", "orchestrator", result);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException)
        {
            diagnostic = "Current host diagnostic could not complete: " + ex.Message;
            await journal.AppendAsync("startup.recovery.probe.failed", "deployment", "orchestrator", new { error = diagnostic });
        }
        ct.ThrowIfCancellationRequested();
        bool Matches(BugTicket bug) => bug.Status != BugStatus.Resolved && bug.ReportedBy == AgentRole.LogAnalyst
            && bug.LogEvidenceIds.Any(anchorIds.Contains);
        var retired = new List<string>();
        foreach (var task in state.Plan?.Tasks.ToList() ?? [])
        {
            var bugs = state.Bugs.Where(b => b.TaskId == task.Id).ToList();
            // Never remove real source work, accepted increments, in-flight attempts, dependencies or unrelated findings.
            if (!task.IsRepair || task.Status is WorkStatus.Done or WorkStatus.Running
                || !task.Description.StartsWith("Runtime log analysis identified a probable defect.", StringComparison.Ordinal)
                || bugs.Count == 0 || !bugs.All(Matches)
                || state.Plan!.Tasks.Any(t => t.DependsOn.Contains(task.Id))
                || state.Sprints.Any(s => s.TaskResults.TryGetValue(task.Id, out var result) && result == WorkStatus.Done)) continue;
            foreach (var bug in bugs)
            {
                bug.TaskId = "deployment";
                bug.Title = $"Startup recovery: {bug.Id} — konfiguracja uruchomienia (poprzednio {task.Id})";
                bug.Description += $"\n\nHost startup recovery: reassigned from {task.Id} to deployment based on supervisor evidence in session {session}. "
                    + "Source defect was NOT established. Ticket remains open until Deployer verification, direct service probe and Reviewer approval pass.";
                bug.Status = BugStatus.Open;
                bug.UpdatedAt = DateTimeOffset.UtcNow;
                bug.StopTiming(bug.UpdatedAt);
            }
            state.Plan!.Tasks.Remove(task);
            state.RetiredTasks.Add(new(task, "deployment", "Misrouted host startup/readiness failure; not a completed source fix. Original attempt, feedback and checkpoint remain archived.", DateTimeOffset.UtcNow));
            retired.Add(task.Id);
        }
        var tracker = new BugTracker(store, journal);
        var description = $"Host startup failure in session {session}: {state.Runtime.Error}\n"
            + $"Archive: .factory/runtime/{session}/logs.jsonl\n"
            + "Inspect the EXACT supervisor command, workingDirectory, Vite application root/configuration/proxy and health route. "
            + "A successful isolated frontend/E2E test or wrapper launch does not validate these declarations. Do not ask Developer to change accepted application code without a reproduced source defect.\n"
            + Json.Serialize(state.Deployment.Plan.Services) + "\n\n" + diagnostic;
        // The old source ticket, if reassigned, supplies the same actionable host evidence. Do not duplicate or resolve it.
        if (!state.Bugs.Any(b => b.TaskId == "deployment" && b.Status != BugStatus.Resolved && b.LogEvidenceIds.Any(anchorIds.Contains)))
            await tracker.ReportAsync(state, new WorkItem { Id = "deployment", Title = "Supervisor startup/readiness" }, null,
                description, logEvidenceIds: anchors.Select(l => l.Id).ToArray());
        state.Deployment.Status = WorkStatus.Pending;
        state.Deployment.FailureKind = FailureKind.None;
        state.Deployment.Error = description;
        state.Deployment.LastRecoveredStartupSession = session;
        store.Save(state);
        await journal.AppendAsync("startup.recovery.routed", "deployment", "orchestrator", new
        {
            session, retiredTasks = retired, evidenceIds = anchorIds, decision = "Deployer owns startup triage. No source fix or bug resolution claimed."
        });
    }
}
