namespace SoftwareFactory.Core;

public static class SprintPlanner
{
    public static bool IsQualityFailure(WorkItem task) => task.FailureKind == FailureKind.Quality
        || (task.FailureKind == FailureKind.None && (task.Error?.StartsWith("QA: ", StringComparison.Ordinal) == true
            || task.Error?.StartsWith("Reviewer: ", StringComparison.Ordinal) == true
            || task.Error?.StartsWith("Verification failed (", StringComparison.Ordinal) == true));

    public static bool IsDeploymentQualityFailure(DeploymentStage stage) => stage.FailureKind == FailureKind.Quality
        || (stage.FailureKind == FailureKind.None && (stage.Error?.StartsWith("Deployment reviewer rejected scripts: ", StringComparison.Ordinal) == true
            || stage.Error?.StartsWith("Verification failed (", StringComparison.Ordinal) == true));

    public static List<string> SelectTasks(ProjectState state, int capacity)
    {
        var tasks = state.Plan?.Tasks ?? throw new InvalidOperationException("Missing plan.");
        var openBugTasks = state.Bugs.Where(b => b.Status != BugStatus.Resolved)
            .Select(b => b.SourceRepairTaskId ?? b.TaskId).ToHashSet(StringComparer.Ordinal);
        var candidates = tasks.Where(t => t.Status != WorkStatus.Done)
            .OrderByDescending(t => openBugTasks.Contains(t.Id))
            .ThenByDescending(t => t.Status == WorkStatus.Failed)
            .ToList(); // OrderBy preserves the architect's order for equal priorities.
        var selected = new List<string>();
        while (selected.Count < capacity)
        {
            var next = candidates.FirstOrDefault(t => !selected.Contains(t.Id)
                && t.DependsOn.All(id => tasks.Single(parent => parent.Id == id).Status == WorkStatus.Done || selected.Contains(id)));
            if (next is null) break;
            selected.Add(next.Id);
        }
        return selected;
    }

    public static SprintRecord Begin(ProjectState state, List<string> tasks)
    {
        var number = state.Sprints.Select(s => s.Number).DefaultIfEmpty(0).Max() + 1;
        var sprint = new SprintRecord
        {
            Number = number, Id = $"sprint-{number:D4}", TaskIds = tasks, Report = new(),
            Kind = state.Bugs.Any(b => b.Status != BugStatus.Resolved)
                || state.Plan!.Tasks.Any(t => tasks.Contains(t.Id) && (t.IsRepair || t.Status == WorkStatus.Failed))
                || state.Deployment.Status == WorkStatus.Failed ? SprintKind.Correction : SprintKind.Mvp
        };
        state.Sprints.Add(sprint);
        state.ActiveSprintId = sprint.Id;
        foreach (var bug in state.Bugs.Where(b => b.Status != BugStatus.Resolved && (tasks.Contains(b.TaskId) || b.TaskId == "deployment")))
            BugTracker.LinkSprint(state, bug);
        return sprint;
    }

    public static void Finish(ProjectState state, SprintRecord sprint, SprintStatus status, string summary)
    {
        sprint.Status = status;
        sprint.FinishedAt = DateTimeOffset.UtcNow;
        sprint.Summary = summary;
        sprint.TaskResults = state.Plan!.Tasks.Where(t => sprint.TaskIds.Contains(t.Id)).ToDictionary(t => t.Id, t => t.Status);
        sprint.RemainingBugIds = state.Bugs.Where(b => sprint.BugIds.Contains(b.Id) && b.Status != BugStatus.Resolved).Select(b => b.Id).ToList();
        state.ActiveSprintId = null;
    }

    public static WorkItem AddRegressionRepair(ProjectState state, string failure, string? deploymentTestPath = null)
    {
        var plan = state.Plan ?? throw new InvalidOperationException("Missing plan.");
        if (plan.Tasks.Count >= 100) throw new InvalidOperationException("Task limit reached; cannot append regression repair automatically.");
        var number = 1;
        while (plan.Tasks.Any(t => t.Id == $"repair-{number:D4}") || state.RetiredTasks.Any(t => t.Task.Id == $"repair-{number:D4}")) number++;
        var paths = plan.Tasks.Where(t => !t.IsRepair).SelectMany(t => t.OwnedPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var framework = deploymentTestPath?.EndsWith(".csproj", StringComparison.Ordinal) == true;
        var source = deploymentTestPath?.StartsWith("src/", StringComparison.Ordinal) == true;
        var proxy = source && DeploymentRegressionRecovery.ProxyConfig(deploymentTestPath!);
        if (framework || source)
            paths = [deploymentTestPath!];
        else if (deploymentTestPath is not null)
            paths = paths.Where(path => path.StartsWith("src/", StringComparison.Ordinal)
                || state.Business.Import is { } import && PlanValidator.IsImportedTaskPath(path, import)).Append(deploymentTestPath).ToList();
        paths = paths.Where(path => !paths.Any(other => other != path && path.StartsWith(other + "/", StringComparison.OrdinalIgnoreCase))).ToList();
        var repair = new WorkItem
        {
            Id = $"repair-{number:D4}", IsRepair = true,
            Title = framework ? "Naprawić konfigurację projektu testowego .NET (NETSDK1013)"
                : proxy ? "Usunąć dane prywatne z logów błędów proxy Vite"
                : source ? $"Naprawić błąd uruchomienia w {Path.GetFileName(deploymentTestPath)}"
                : deploymentTestPath is null ? "Naprawic regresje koncowej weryfikacji MVP" : "Zbadac i naprawic regresje E2E wykryta podczas wdrozenia",
            Description = (deploymentTestPath is null ? "The host's final regression failed after accepted tasks. "
                : source ? $"Fix the launch regression in {deploymentTestPath}. Preserve the deployment scripts and acceptance gates. "
                    + (proxy ? "For both Vite dev and preview, preserve mounted API rewriting and forward the full query. On upstream reset return HTTP 502 and log only 'API proxy upstream unavailable', with no request URL, exception details or credentials. Verify using an isolated loopback upstream and a synthetic marker. " : "")
                    + "Use a finite isolated reproduction for this source task. The Deployer's latest launch harness may exist only in the saved deployment workspace. The host reruns it after source acceptance. "
                : framework ? $"The deployment gate reproduced NETSDK1013 in {deploymentTestPath}. Check MSBuild property inheritance and restore the target framework using the established project configuration. Verify dotnet test on a clean copy without bin/obj and confirm tests actually ran. Do not change application behavior or suppress tests. "
                : $"The deployment test wrapper failed in the accepted browser scenario {deploymentTestPath}. Determine whether application behavior or the regression test is at fault. Preserve keyboard navigation, route and acceptance assertions; do not skip tests, disable default tracing or raise timeouts to mask the failure. ")
                + "Inspect the current accepted implementation and fix this specific defect incrementally. "
                + "Do not rebuild the application, remove regression tests, weaken checks or add unrelated features. Details are in the linked bug ticket.\n"
                + (failure.Length > 16000 ? failure[^16000..] : failure),
            DependsOn = plan.Tasks.Where(t => t.Status == WorkStatus.Done).Select(t => t.Id).ToList(),
            OwnedPaths = paths,
            AcceptanceCriteria = ["The reported regression is fixed and has a meaningful regression test.", "All declared final build/test commands pass without weakening existing checks.", "QA and Reviewer approve the actual fix; no invented test evidence."],
            Verification = plan.Verification.ToList()
        };
        PlanValidator.Validate(new FactoryPlan { Architecture = plan.Architecture, Tasks = [.. plan.Tasks, repair], Verification = plan.Verification }, state.Business.Import);
        plan.Tasks.Add(repair);
        return repair;
    }
}
