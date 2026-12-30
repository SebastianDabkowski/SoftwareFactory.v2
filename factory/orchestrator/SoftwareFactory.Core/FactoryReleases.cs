namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    // Called after the accepted sprint report and its source fingerprint are durable, before the next sprint.
    // Publishing to Stage or Production is always an operator decision.
    private async Task ArchiveReleaseAsync(ProjectState state, SprintRecord sprint, EventJournal journal, CancellationToken ct)
    {
        if (sprint.Status != SprintStatus.Completed || sprint.Report?.Version.Version is null) return;
        var phase = "przygotowanie planu uruchomienia";
        try
        {
            StageReleaseSnapshot release;
            if (state.Status == ProjectStatus.Completed)
            {
                if (state.Deployment.Plan?.StageServices is not { Count: > 0 }) return; // legacy upgrade by the CLI
                // PrepareDeploymentAsync verified the accepted services and final regression before Finish.
                phase = "zapis zweryfikowanej wersji";
                release = StageReleaseSnapshots.Create(store, state);
            }
            else
            {
                if (sprint.Report.Tasks.Count == 0 || sprint.Report.Tasks.Any(t => t.Status != WorkStatus.Done)
                    || sprint.RemainingBugIds.Count != 0 || state.Bugs.Any(b => b.Status != BugStatus.Resolved)) return;
                var source = store.ProjectPath(state.Name);
                var prior = StageReleaseSnapshots.List(store, state).FirstOrDefault();
                var plan = state.Deployment.Plan?.StageServices is { Count: > 0 } ? state.Deployment.Plan
                    : prior is not null ? StageReleaseSnapshots.ReadDeployment(store, state.Name, prior.Id) : null;
                if (plan is null)
                {
                    if (!WorkspaceManager.Hashes(source).Keys.Any(IsApplicationEntry)) return;
                    plan = await PlanReleaseAsync(state, source, journal, ct);
                }
                var stage = DeploymentValidator.StagePlan(plan, increment: true);
                DeploymentValidator.ValidateStageCommands(stage, source);
                DeploymentValidator.ValidateBrowserEntryPoint(stage, source);
                phase = "próba uruchomienia na czystej kopii";
                var artifacts = DeploymentArtifactEvidence.Begin(store, state.Name, source);
                await VerifyStageServiceLaunchAsync(state.Name, stage, source, journal, ct, [], artifacts);
                artifacts.Complete();
                phase = "zapis zweryfikowanej wersji";
                release = StageReleaseSnapshots.CreateIncrement(store, state, sprint, plan);
            }
            await journal.AppendAsync("release.available", "deployment", "orchestrator",
                new { sprintId = sprint.Id, release.Id, release.Version, release.Fingerprint });
            onActivity?.Invoke($"Wydanie {release.Version} jest gotowe do wdrożenia na Stage lub Prod.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // A failed optional release must not change acceptance or trigger another rework loop.
            sprint.ReleaseError = $"Nie wystawiono wersji. Nie powiodło się {phase}.";
            store.SaveStateSnapshot(state);
            await journal.AppendAsync("release.unavailable", "deployment", "orchestrator",
                new { sprintId = sprint.Id, phase, error = ex.GetType().Name });
            onActivity?.Invoke(sprint.ReleaseError);
        }
    }

    private static bool IsApplicationEntry(string file) =>
        !file.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) && !file.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
        && (Path.GetFileName(file) is "package.json" or "Program.cs" or "server.mjs" or "server.js" or "app.py" or "main.py"
            or "main.go" or "pom.xml" or "Cargo.toml" or "index.html" || file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));

    private async Task<LocalDeployment> PlanReleaseAsync(ProjectState state, string source, EventJournal journal, CancellationToken ct)
    {
        var inspection = Directory.CreateTempSubdirectory("sf-release-plan-");
        try
        {
            StageReleaseSnapshots.CopySource(source, inspection.FullName);
            var team = new AgentCoordinator(store, options, agents, journal);
            var plan = await team.PlanIncrementAsync(inspection.FullName, state.Name, ct);
            // The verification list comes from the approved project. A launch plan cannot replace its tests.
            plan.Verification = state.Plan!.Verification;
            plan.LaunchVerification = [];
            plan.Services = [];
            var stage = DeploymentValidator.StagePlan(plan, increment: true);
            DeploymentValidator.ValidateStageCommands(stage, inspection.FullName);
            var review = await team.ExecuteAsync(AgentRole.Reviewer, "deployment", inspection.FullName,
                "Read-only review of the proposed commands for an intermediate increment. Check the actual source, clean preparation, "
                + "mount, ports, isolation, credentials and persistent data. No final deployment scripts are required at this step. "
                + "The host probes the launch separately. Do not execute anything. Return status=complete, approved=true only "
                + "when safe and credible, summary and messages=[].\n" + Json.Serialize(stage), ct);
            if (!review.Approved) throw new InvalidDataException("Release plan not approved.");
            return plan;
        }
        finally { inspection.Delete(recursive: true); }
    }
}
