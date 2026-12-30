namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    public static IReadOnlyList<TicketComment> PendingIntegrationReviews(WorkItem task) =>
        QaPreviewPolicy.PendingIntegrationReviews(task);

    public static bool CanRepairDevIntegration(FactoryStore store, ProjectState state, WorkItem task, int afterAttempt = 0) =>
        QaPreviewPolicy.CanVerifyIntegrations(store, state, task)
        && PendingIntegrationReviews(task).Any(c => c.Attempt > afterAttempt);
}

/// <summary>Short-lived diagnostic copy for an Architect-approved repair. Independent QA gets its own fresh lease.</summary>
internal sealed class RepairDevPreview : IAsyncDisposable
{
    private readonly DirectoryInfo source = Directory.CreateTempSubdirectory("sf-repair-dev-");
    internal QaPreviewHost? Host { get; private set; }
    internal string Instructions { get; private set; } = "";

    private RepairDevPreview() { }

    internal static async Task<RepairDevPreview?> TryStartAsync(FactoryStore store, ProjectState state, WorkItem task,
        string workspace, FactoryOptions options, ICommandRunner commands, EventJournal journal, CancellationToken ct)
    {
        if (!options.EnableRepairDev || state.Deployment.Plan is not { } plan || !QaIntegrationStubs.Supports(workspace, plan))
            return null;
        var lease = new RepairDevPreview();
        var phase = "prepare";
        var ready = false;
        try
        {
            var url = QaPublicAddress.Create(options.PublicAppOrigin, Environment.GetEnvironmentVariable("FACTORY_PUBLIC_ORIGIN"), state.Name);
            DeploymentValidator.ValidatePreview(plan);
            StageReleaseSnapshots.CopySource(workspace, lease.source.FullName);
            // The snapshot deliberately omits bin/obj. Build only an approved .NET service that expects a prior build.
            foreach (var service in plan.Services.Where(s => s.Command.FileName == "dotnet"
                && s.Command.Arguments.FirstOrDefault() == "run" && s.Command.Arguments.Contains("--no-build")))
            {
                phase = "build";
                var build = new CommandSpec("dotnet", ["build", "--disable-build-servers", "--nologo"],
                    service.Command.WorkingDirectory, 300, true);
                var result = await commands.RunAsync(build, lease.source.FullName, ct);
                if (result.ExitCode != 0) throw new IOException("Dev diagnostic build failed.");
            }
            phase = "start";
            lease.Host = await QaPreviewHost.StartAsync(store, state.Name, lease.source.FullName, plan, commands, ct,
                url, emailRequired: QaPreviewBootstrap.RejectedUsername(task.Error), useIntegrationStubs: true);
            phase = "route";
            await QaPublicAddress.VerifyAsync(url, lease.Host.SessionId, ct);
            lease.Host.EnsureAlive();
            if (lease.Host.BindingSocket is null) throw new IOException("Missing Dev diagnostic binding.");
            lease.Instructions = $"\nREPAIR DEV: {url.AbsoluteUri} runs a separate copy of the restored candidate for this turn. "
                + "You may diagnose and test with synthetic data on this Dev lease, its disposable database through the application API, "
                + "and its local stubs. Do not edit the running copy, host, router or database directly. Only edit your task workspace. "
                + "Set the project-specific mounted UI and API URLs explicitly and pass the inherited FACTORY_QA_BINDING_SOCKET "
                + "to the hosted test runner. Keep local tests separate. Never print secrets. Independent QA uses a new lease. "
                + lease.Host.BootstrapInstructions + lease.Host.IntegrationInstructions;
            await journal.AppendAsync("task.repair.dev.ready", task.Id, "orchestrator", new { task.Attempts, url = url.AbsoluteUri });
            ready = true;
            return lease;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or HttpRequestException
            or TimeoutException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            await journal.AppendAsync("task.repair.dev.unavailable", task.Id, "orchestrator", new { task.Attempts, phase, error = ex.GetType().Name });
            // Diagnostics may be unavailable precisely because a repair is required. The independent QA gate remains mandatory.
            return null;
        }
        finally { if (!ready) await lease.DisposeAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { if (Host is not null) await Host.DisposeAsync(); }
        finally { source.Delete(recursive: true); }
    }
}
