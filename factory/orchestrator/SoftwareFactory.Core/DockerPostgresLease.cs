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
        return await StartAsync(spec, store.ProjectPath(project), commands, ct, storage, environment);
    }

    private static async Task<DockerPostgresLease?> StartAsync(LocalPostgres? spec, string root, ICommandRunner commands,
        CancellationToken ct, RuntimePostgresStorage? storage, FactoryEnvironment environment = FactoryEnvironment.Dev)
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
        var reconnect = environment is FactoryEnvironment.Stage or FactoryEnvironment.Production && storage is not null && create.ExitCode != 0
            && create.Output.Contains("Conflict", StringComparison.OrdinalIgnoreCase) && create.Output.Contains(name, StringComparison.Ordinal);
        var restart = false;
        if (reconnect)
            (id, restart) = await FindReleaseDatabaseAsync(storage!, commands, root, name, image,
                environment == FactoryEnvironment.Stage && available.ExitCode == 0 ? available.Output.Trim() : null, ct);
        else if (create.ExitCode != 0 || id.Length != 64 || !id.All(char.IsAsciiHexDigit))
            throw new IOException("Could not create managed local PostgreSQL. Check Docker Linux mode and image availability. "
                + create.Output.Replace(password, "[REDACTED]", StringComparison.Ordinal));
        var lease = new DockerPostgresLease(commands, root, id, password, storage?.Volume);
        try
        {
            if (!reconnect || restart) await lease.CheckedAsync(["start", id], ct, 40);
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
            if (restart) await CheckIdleAsync(storage!, commands, root, id, ct);
            if (storage is not null && !reconnect)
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
            if (!reconnect) await lease.DisposeAsync();
            throw;
        }
    }

    // Called only under the target supervisor lease, after RuntimePostgresStorage has verified the volume owner.
    // Adopt a live, unused database after a host restart, never destroy a conflicting container by name.
    private static async Task<(string Id, bool Restart)> FindReleaseDatabaseAsync(RuntimePostgresStorage storage, ICommandRunner commands,
        string root, string name, string image, string? stageImage, CancellationToken ct)
    {
        const string format = "{{.Id}}|{{.Name}}|{{.Config.Image}}|{{.State.Running}}|{{range .Mounts}}{{.Name}}:{{.Destination}};{{end}}|{{.HostConfig.NetworkMode}}";
        var inspect = await commands.RunAsync(new("docker", ["inspect", "--type", "container", "--format", format, name],
            TimeoutSeconds: 10), root, ct);
        var fields = inspect.Output.Trim().Split('|');
        var target = storage.MajorVersion >= 18 ? "/var/lib/postgresql" : "/var/lib/postgresql/data";
        if (inspect.ExitCode != 0 || fields.Length != 6 || fields[0].Length != 64 || !fields[0].All(char.IsAsciiHexDigit)
            || fields[1] != "/" + name || fields[2] != image || fields[3] is not ("true" or "false")
            || fields[4] != $"{storage.Volume}:{target};" || fields[5] != "bridge")
            throw new IOException("Conflicting PostgreSQL container does not match the saved release database. Nothing was stopped.");
        var id = fields[0];
        if (fields[3] == "true")
        {
            await CheckIdleAsync(storage, commands, root, id, ct);
            return (id, false);
        }

        // A reboot leaves a durable Docker container exited. Restart only the *same* Stage
        // container, by ID, with its original private volume, stock image and loopback binding.
        if (stageImage is not { Length: 71 } || !stageImage.StartsWith("sha256:", StringComparison.Ordinal)
            || !stageImage[7..].All(char.IsAsciiHexDigit))
            throw new IOException("Only a verified Stage database can be restarted.");
        const string profile = "{{.Image}}|{{.State.Status}}|{{.HostConfig.Privileged}}|{{json .HostConfig.PortBindings}}|{{json .Config.Entrypoint}}|{{json .Config.Cmd}}|{{range .Mounts}}{{.Type}}:{{.RW}};{{end}}";
        const string expected = """|exited|false|{"5432/tcp":[{"HostIp":"127.0.0.1","HostPort":""}]}|["docker-entrypoint.sh"]|["postgres"]|volume:true;""";
        var config = await commands.RunAsync(new("docker", ["inspect", "--type", "container", "--format", profile, id],
            TimeoutSeconds: 10), root, ct);
        if (config.ExitCode != 0 || config.Output.Trim() != stageImage + expected)
            throw new IOException("Stopped Stage database configuration changed. No container was started.");
        var writers = await commands.RunAsync(new("docker", ["ps", "--quiet", "--filter", "volume=" + storage.Volume],
            TimeoutSeconds: 10), root, ct);
        if (writers.ExitCode != 0 || !string.IsNullOrWhiteSpace(writers.Output))
            throw new IOException("Could not confirm exclusive use of the Stage volume. No container was started.");
        return (id, true);
    }

    private static async Task CheckIdleAsync(RuntimePostgresStorage storage, ICommandRunner commands, string root, string id, CancellationToken ct)
    {
        const string clients = "SELECT count(*) FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND backend_type='client backend'";
        var check = await commands.RunAsync(new("docker", ["exec", "--env", "PGPASSWORD", id, "psql", "-X", "-w",
            "-h", "127.0.0.1", "-U", "postgres", "-d", Database, "-Atq", "-c", clients], TimeoutSeconds: 10),
            root, ct, new Dictionary<string, string> { ["PGPASSWORD"] = storage.Password });
        if (check.ExitCode != 0 || check.Output.Trim() != "0")
            throw new IOException("Release PostgreSQL identity could not be confirmed or another client is connected. Nothing was stopped.");
    }

    internal async Task<bool> IsDisposableAtAsync(int port, CancellationToken ct) =>
        volume is null && (await CheckedAsync(["port", id, "5432/tcp"], ct, 5)).Trim() == $"127.0.0.1:{port}";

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
