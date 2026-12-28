namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    /// <summary>Upgrade a legacy accepted deployment without changing its development plan or source files.</summary>
    public async Task EnsureStagePlanAsync(string project, bool allowExecution, CancellationToken ct = default)
    {
        if (!allowExecution) throw new InvalidOperationException("Preparing a stage plan requires execution consent.");
        options.Validate();
        using var projectLock = store.LockProject(project);
        var state = store.Load(project);
        if (AutomaticLaunchGuard.BlockReason(store, project) is { } reason)
            throw new InvalidOperationException("Cannot prepare stage plan: " + reason);
        var accepted = state.Deployment.Plan;
        if (state.Deployment.Status != WorkStatus.Done || accepted is null)
            throw new InvalidOperationException("Development deployment is not accepted.");
        if (accepted.StageServices is { Count: > 0 })
        {
            DeploymentValidator.StagePlan(accepted);
            if (state.StagePlanError is not null) { state.StagePlanError = null; store.Save(state); }
            return;
        }
        using var journal = new EventJournal(store.HistoryPath(project), onActivity);
        try
        {
            var workspace = new WorkspaceManager(store).CreateForInspection(project, new WorkItem { Id = "stage-planning", Attempts = 1 });
            var team = new AgentCoordinator(store, options, agents, journal);
            await journal.AppendAsync("stage.plan.started", "stage-planning", "Deployer", new { reason = "legacy deployment has no stage plan" });
            var candidate = await team.ExecuteAsync(AgentRole.Deployer, "deployment", workspace.Root,
                "STAGE PLAN UPGRADE for an already accepted project. Inspect this isolated snapshot. Do not modify files. "
                + "Return status=complete or needsVerification, messages=[], with deployment.stageServices and deployment.stagePreparation. "
                + "stageServices must declare all direct foreground services, using separate loopback ports from the existing development services. "
                + "Configure any frontend API proxy to the stage backend, include proxyHealthUrl where applicable. "
                + "stagePreparation must contain finite commands to install dependencies and build in a clean source snapshot when needed. "
                + "Do not depend on development runtime data or services, do not contain secrets, and use the host-provided isolated FACTORY_DATA_DIR and PostgreSQL. "
                + "Do not claim the plan has run; the host checks the launch separately. The existing development plan remains unchanged.\n"
                + "ACCEPTED DEVELOPMENT PLAN:\n" + Json.Serialize(accepted) + "\nARCHITECTURE:\n" + state.Plan?.Architecture, ct);
            var proposed = candidate.Deployment ?? throw new InvalidDataException("Deployer did not return a stage plan.");
            var merged = Json.Parse<LocalDeployment>(Json.Serialize(accepted));
            merged.StageServices = proposed.StageServices;
            merged.StagePreparation = proposed.StagePreparation;
            DeploymentValidator.StagePlan(merged);
            var handoff = await team.RecordHandoffAsync(AgentRole.Deployer, AgentRole.Reviewer, "stage-planning", candidate.Summary);
            var review = await team.ExecuteAsync(AgentRole.Reviewer, "stage-planning", workspace.Root,
                "Review the proposed stage-only plan against the accepted application and development configuration. "
                + "Check commands, directories, isolated data and separate ports. This is a static review: runtime verification has not yet been performed. "
                + "Do not modify files. Return status=complete, messages=[], approved=true only if the plan is credible.\n"
                + Json.Serialize(new { deployment = merged, deployerSummary = candidate.Summary }), ct, handoff.Id);
            if (!review.Approved) throw new InvalidDataException("Stage plan rejected by Reviewer: " + review.Summary);
            accepted.StageServices = merged.StageServices;
            accepted.StagePreparation = merged.StagePreparation;
            state.StagePlanError = null;
            store.Save(state);
            await journal.AppendAsync("stage.plan.prepared", "stage-planning", "Deployer", new { accepted.StageServices, accepted.StagePreparation, review = review.Summary });
        }
        catch (Exception ex)
        {
            state.StagePlanError = ex.Message;
            store.Save(state);
            await journal.AppendAsync("stage.plan.failed", "stage-planning", "orchestrator", new { error = ex.Message });
            throw;
        }
    }
}
