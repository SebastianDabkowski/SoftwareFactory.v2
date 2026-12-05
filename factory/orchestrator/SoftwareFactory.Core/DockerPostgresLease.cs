using System.Security.Cryptography;

namespace SoftwareFactory.Core;

/// <summary>One owned loopback PostgreSQL container; only supervised runtimes mount durable project data.</summary>
internal sealed class DockerPostgresLease(ICommandRunner commands, string root, string id, string password, string? volume) : IAsyncDisposable
{
    public const int StartupBudgetSeconds = 380;
    public const string Database = "factory_local";
    public string ContainerId => id;
    public string? Volume => volume;
    public IReadOnlyDictionary<string, string> Environment { get; private set; } = new Dictionary<string, string>();
    public string Redact(string text) => text.Replace(password, "[REDACTED]", StringComparison.Ordinal);

    public static Task<DockerPostgresLease?> StartAsync(LocalPostgres? spec, string root, ICommandRunner commands, CancellationToken ct) =>
        StartAsync(spec, root, commands, ct, null);

    public static async Task<DockerPostgresLease?> StartRuntimeAsync(LocalPostgres? spec, FactoryStore store, string project, ICommandRunner commands, CancellationToken ct, FactoryEnvironment environment = FactoryEnvironment.Dev)
    {
        if (spec is null) return null;
        DeploymentValidator.ValidatePostgres(spec);
        var storage = await RuntimePostgresStorage.GetAsync(store, project, spec, commands, ct, environment);
        return await StartAsync(spec, store.ProjectPath(project), commands, ct, storage);
    }

    private static async Task<DockerPostgresLease?> StartAsync(LocalPostgres? spec, string root, ICommandRunner commands, CancellationToken ct, RuntimePostgresStorage? storage)
    {
        if (spec is null) return null;
        DeploymentValidator.ValidatePostgres(spec);
        ct.ThrowIfCancellationRequested();
        var password = storage?.Password ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        // A previous unclean shutdown may leave a container alive. Docker must reject a second writer.
        var name = storage is null ? "sf-local-pg-" + Guid.NewGuid().ToString("N") : "sf-runtime-pg-" + storage.Owner.ToLowerInvariant();
        var image = $"postgres:{spec.MajorVersion}-alpine";
        var available = await commands.RunAsync(new("docker", ["image", "inspect", "--format", "{{.Id}}", image], TimeoutSeconds: 15), root, ct);
        if (available.ExitCode != 0)
        {
            var pull = await commands.RunAsync(new("docker", ["pull", image], TimeoutSeconds: 180), root, ct);
            if (pull.ExitCode != 0) throw new IOException("Managed PostgreSQL could not pull the official image. Check Docker Linux mode and registry access. " + pull.Output);
        }
        ct.ThrowIfCancellationRequested();
        // Finish the short container creation even on caller cancellation, so a successful create
        // yields an owned ID for cleanup. Image pulls above are separately cancellable.
        string[] storageArgs = storage is null ? ["--rm"] : ["--mount", storage.Mount];
        var create = await commands.RunAsync(new("docker", ["create", "--pull=never", .. storageArgs, "--name", name, "--publish", "127.0.0.1::5432",
            "--env", "POSTGRES_DB=" + Database, "--env", "POSTGRES_PASSWORD", image], TimeoutSeconds: 15),
            root, CancellationToken.None, new Dictionary<string, string> { ["POSTGRES_PASSWORD"] = password });
        var id = create.Output.TrimStart().Split('\n', 2)[0].Trim();
        if (create.ExitCode != 0 || id.Length != 64 || !id.All(char.IsAsciiHexDigit))
            throw new IOException("Could not create managed local PostgreSQL. Check Docker Linux mode and image availability. "
                + create.Output.Replace(password, "[REDACTED]", StringComparison.Ordinal));
        var lease = new DockerPostgresLease(commands, root, id, password, storage?.Volume);
        try
        {
            await lease.CheckedAsync(["start", id], ct, 40);
            var mapping = (await lease.CheckedAsync(["port", id, "5432/tcp"], ct)).Trim();
            const string loopback = "127.0.0.1:";
            if (!mapping.StartsWith(loopback, StringComparison.Ordinal)
                || !int.TryParse(mapping.AsSpan(loopback.Length), out var port) || port is < 1 or > 65535)
                throw new IOException("Managed PostgreSQL did not report one valid IPv4 loopback port.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                while (true)
                {
                    // TCP excludes the temporary Unix-socket-only initialization server.
                    var ready = await commands.RunAsync(new("docker", ["exec", id, "pg_isready", "-h", "127.0.0.1", "-U", "postgres", "-d", Database], TimeoutSeconds: 8),
                        root, deadline.Token);
                    if (ready.ExitCode == 0) break;
                    await Task.Delay(300, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new IOException("Managed PostgreSQL did not become ready within 45 seconds."); }
            if (storage is not null)
            {
                // pg_isready proves only server readiness. Confirm that restored data accepts the saved credentials.
                var auth = await commands.RunAsync(new("docker", ["exec", id, "sh", "-c",
                    "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -w -h 127.0.0.1 -U postgres -d factory_local -Atq -c 'SELECT 1'"], TimeoutSeconds: 8), root, ct);
                if (auth.ExitCode != 0 || auth.Output.Trim() != "1")
                    throw new IOException("The persistent PostgreSQL database rejected its saved credentials or database name. Check the original metadata and backup; the volume was not reset.");
            }
            lease.Environment = new Dictionary<string, string>
            {
                [spec.ConnectionStringEnv] = $"Host=127.0.0.1;Port={port};Database={Database};Username=postgres;Password={password}"
            };
            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    private async Task<string> CheckedAsync(string[] args, CancellationToken ct, int timeout = 15)
    {
        var result = await commands.RunAsync(new("docker", args, TimeoutSeconds: timeout), root, ct);
        return result.ExitCode == 0 ? result.Output : throw new IOException($"Managed PostgreSQL: docker {args[0]} failed. {Redact(result.Output)}");
    }

    public async ValueTask DisposeAsync()
    {
        if (volume is not null)
        {
            try { await commands.RunAsync(new("docker", ["stop", "--time", "10", id], TimeoutSeconds: 15), root, CancellationToken.None); }
            catch (TimeoutException) { /* Follow up with owned-ID cleanup; do not touch the volume. */ }
        }
        string[] removal = volume is not null ? ["rm", "--force", id] : ["rm", "--force", "--volumes", id];
        var result = await commands.RunAsync(new("docker", removal, TimeoutSeconds: 25), root, CancellationToken.None);
        if (result.ExitCode != 0 && !result.Output.Contains("No such container", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Managed PostgreSQL cleanup failed for owned container " + id + ". " + Redact(result.Output));
    }
}
