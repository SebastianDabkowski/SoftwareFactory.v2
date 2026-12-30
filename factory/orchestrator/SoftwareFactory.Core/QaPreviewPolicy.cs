namespace SoftwareFactory.Core;

internal static class QaPreviewPolicy
{
    // Workspaces and accepted source snapshots intentionally omit node_modules.
    // Restore only the locked browser package when its requested runner is missing.
    internal static void PrepareBrowserChecks(string root, List<CommandSpec> checks)
    {
        const string dir = "tests/browser";
        var index = checks.FindIndex(c => c is { FileName: "npm", WorkingDirectory: dir, Arguments: ["run", "test:e2e", ..] });
        if (index < 0 || checks.Take(index).Any(c => c is { FileName: "npm", WorkingDirectory: dir, Arguments: ["ci" or "install", ..] }))
            return;
        var path = FactoryStore.SafePath(root, dir);
        if (!File.Exists(FactoryStore.SafePath(path, "package-lock.json"))) return;
        var manifest = FactoryStore.SafePath(path, "package.json");
        if (!File.Exists(manifest) || File.Exists(Path.Combine(path, "node_modules", ".bin", OperatingSystem.IsWindows() ? "playwright.cmd" : "playwright")))
            return;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
            if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !json.RootElement.TryGetProperty("devDependencies", out var dev)
                || dev.ValueKind != System.Text.Json.JsonValueKind.Object || !dev.TryGetProperty("@playwright/test", out _)) return;
        }
        catch (System.Text.Json.JsonException) { return; } // Let npm report the manifest error.
        checks.Insert(index, new("npm", ["ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund"], dir, 300));
    }

    // Review notes and errors may quote a mounted API URL. File ownership grants
    // edit access, even to test-only tasks. Neither declares a browser target.
    internal static bool RequiresPreview(string project, string workspace, WorkItem task)
    {
        if (Directory.Exists(Path.Combine(workspace, "src", "frontend"))) return true;
        var prefix = $"/app/{project}/";
        bool HasMount(string text) => text.Contains(prefix, StringComparison.OrdinalIgnoreCase);
        return HasMount(task.Title) || HasMount(task.Description) || task.AcceptanceCriteria.Any(HasMount)
            || task.Verification.Any(command => command.Arguments.Any(HasMount));
    }

    internal static bool IsProxyObjection(string message) =>
        message.Contains("VITE_BASE_PATH", StringComparison.OrdinalIgnoreCase)
        && message.Contains("/api", StringComparison.OrdinalIgnoreCase)
        && message.Contains("proxy", StringComparison.OrdinalIgnoreCase);

    // A blocked implementer may have inherited a rejected candidate across several attempts.
    // Each gate clears its own requests. An earlier QA approval cannot clear a Reviewer rejection.
    internal static TicketComment[] PendingIntegrationReviews(WorkItem task) =>
        task.FailureKind != FailureKind.DeveloperBlocked ? [] : task.Comments
            .Where(c => c.Attempt > 0 && c.Attempt < task.Attempts
                && c.Author is AgentRole.Qa or AgentRole.Reviewer && c.Kind is "changesRequested" or "approved")
            .OrderBy(c => c.Attempt).GroupBy(c => c.Author).Select(group => group.Last())
            .Where(c => c.Kind == "changesRequested").ToArray();

    // A follow-up report may discuss only the failed browser runner. The previous
    // isolated repair plus a newer open review can establish the need for isolation
    // without the developer having to repeat provider names. This cannot authorize
    // a verification-only retry. Each repair still needs its own Architect decision.
    private static bool HasFollowUpRepair(WorkItem task)
    {
        var review = PendingIntegrationReviews(task).MaxBy(c => c.Attempt);
        if (review is null) return false;
        var repair = task.Comments.LastOrDefault(c => c.Author == AgentRole.SelfFix && c.Kind == "changesRequested"
            && c.Attempt > 0 && c.Attempt < review.Attempt
            && c.Id.StartsWith("self-fix-isolated-repair-", StringComparison.Ordinal)
            && c.Id.EndsWith($"-{c.Attempt}", StringComparison.Ordinal));
        return repair is not null && task.Comments.Any(c => c.Author == AgentRole.Architect && c.Kind == "update"
            && c.Attempt == repair.Attempt && c.Id == $"{task.Id}-{repair.Id}-architecture-Architect-update");
    }

    // A report of an isolation gap permits an Architect review, never a successful QA result.
    // Bind this recovery to the last saved handoff and a host-managed disposable database.
    internal static bool CanVerifyIntegrations(FactoryStore store, ProjectState state, WorkItem task)
    {
        if (state.Deployment.Plan?.Postgres is null || task.Attempts < 1
            || task.FailureKind is not (FailureKind.DeveloperBlocked or FailureKind.Infrastructure)
            || task.Error is not { } error || task.ReworkWorkspace is not { } attempt
            || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary)
            || task.Comments.Any(c => c.Attempt == task.Attempts && c.Kind == "changesRequested"
                && c.Author is AgentRole.Qa or AgentRole.Reviewer)) return false;
        var role = task.FailureKind == FailureKind.DeveloperBlocked ? ImplementationRole.For(task) : AgentRole.Qa;
        var reportsIsolation = error.Contains("preview", StringComparison.OrdinalIgnoreCase)
            && error.Contains("isolat", StringComparison.OrdinalIgnoreCase)
            && (error.Contains("SMTP", StringComparison.OrdinalIgnoreCase) || error.Contains("inFakt", StringComparison.OrdinalIgnoreCase));
        if (!error.StartsWith($"{role} blocked: ", StringComparison.OrdinalIgnoreCase)
            || (!reportsIsolation && !HasFollowUpRepair(task))
            || !task.Comments.Any(c => c.Attempt == task.Attempts && c.Author == role && c.Kind == "blocked")
            || new WorkspaceManager(store).FindAttempt(state.Name, task.Id, task.Attempts) != attempt) return false;
        var workspace = FactoryStore.SafePath(store.WorkspacePath(state.Name, task.Id), FactoryStore.ValidateId(attempt));
        return RequiresPreview(state.Name, workspace, task)
            && File.Exists(FactoryStore.SafePath(workspace, "tests/browser/support/stubs/inFaktStub.ts"))
            && File.Exists(FactoryStore.SafePath(workspace, "tests/browser/support/stubs/smtpStub.ts"));
    }

    // Only recover saved attempts which stopped at preview planning or startup and for which
    // the host now has a specific correction. A real application rejection still
    // requires development, followed by the usual QA and review gates.
    internal static bool CanRecheck(FactoryStore store, string project, WorkItem task)
    {
        if (task.FailureKind != FailureKind.Infrastructure
            || task.Error is not { } error
            || string.IsNullOrWhiteSpace(task.Execution.DeveloperSummary) || task.ReworkWorkspace is not { } checkpoint)
            return false;
        var workspace = FactoryStore.SafePath(store.WorkspacePath(project, task.Id), FactoryStore.ValidateId(checkpoint));
        if (!Directory.Exists(workspace) || !File.Exists(workspace + ".baseline.json")) return false;
        if (error.StartsWith("QA preview service failed. Service: ", StringComparison.Ordinal)
            && error.Contains("MODULE_NOT_FOUND", StringComparison.Ordinal))
        {
            // Only retry the exact missing entry in the saved service and workspace.
            // An error inside the application or a missing transitive dependency is different.
            var services = store.Load(project).Deployment.Plan?.Services;
            var service = services?.FirstOrDefault(s => FrontendMount.IsFrontend(s)
                && error.StartsWith($"QA preview service failed. Service: {s.Name};", StringComparison.Ordinal));
            if (service is null || !ViteLaunch.Matches(service.Command)) return false;
            var directory = FactoryStore.SafePath(workspace, service.Command.WorkingDirectory);
            var entry = FactoryStore.SafePath(directory, ViteLaunch.Entry);
            return error.Contains($"Cannot find module '{entry}'", StringComparison.Ordinal)
                && !File.Exists(entry) && ViteLaunch.CanRestore(directory);
        }
        if (error == "Cannot prepare temporary QA preview: Invalid or duplicate service name/startup timeout.") return true;
        const string planning = "Cannot prepare temporary QA preview: ";
        if (error == planning + "Managed PostgreSQL requires majorVersion 15..18 and an ASP.NET Core ConnectionStrings__<name> environment key (no credentials)."
            || error == planning + DeploymentValidator.PostgresVersionError || error == planning + DeploymentValidator.PostgresKeyError)
            return true;
        if (!error.StartsWith("Cannot prepare temporary QA preview: Deployer blocked:", StringComparison.Ordinal)) return false;
        if (!RequiresPreview(project, workspace, task)) return true;
        return File.Exists(Path.Combine(workspace, "src", "frontend", "package.json"))
            && (IsProxyObjection(error) || (error.Contains("CRM_DEV_API_ORIGIN", StringComparison.Ordinal)
                && error.Contains("CRM_BOOTSTRAP_ADMIN_NAME", StringComparison.Ordinal)));
    }
}
