namespace SoftwareFactory.Core;

/// <summary>Explicit maintenance action for the local Windows Docker Desktop Linux engine.</summary>
public static class DockerDesktopRepair
{
    public static async Task<string?> CheckAndRepairAsync(ICommandRunner commands, string root, string? dockerHost, CancellationToken ct)
    {
        // Never apply Docker Desktop maintenance to a user-selected remote daemon or a different engine.
        if (!string.IsNullOrWhiteSpace(dockerHost))
            return "Docker repair refused: DOCKER_HOST is set. Only the local desktop-linux engine is supported.";
        try
        {
            var context = await RunAsync(["context", "show"]);
            var endpoint = await RunAsync(["context", "inspect", "desktop-linux", "--format", "{{.Endpoints.docker.Host}}"]);
            if (context != "desktop-linux" || !endpoint.Equals("npipe:////./pipe/dockerDesktopLinuxEngine", StringComparison.OrdinalIgnoreCase))
                return "Docker repair refused: the current engine is not the local Windows Docker Desktop Linux engine.";

            // Pin all engine commands to the checked context, even if the default changes mid-repair.
            var error = await DockerQaPreflight.CheckAsync(commands, root, ct, context: "desktop-linux");
            if (error is null || !DockerQaPreflight.IsReadOnlyStorage(error)) return error;

            var listed = await RunAsync(["--context", "desktop-linux", "ps", "--quiet", "--no-trunc"]);
            var ids = listed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length > 0)
            {
                if (ids.Any(id => id.Length != 64 || !id.All(char.IsAsciiHexDigit)))
                    return "Docker repair refused: could not safely identify containers reported by Docker.";
                // Inspect actual state: after a storage failure `ps` can show a dead container as Up.
                var inspected = await RunAsync(["--context", "desktop-linux", "container", "inspect", "--format", "{{.State.Status}} {{.Name}}", .. ids]);
                var rows = inspected.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (rows.Length != ids.Length || rows.Any(row => row.IndexOf(' ') <= 0))
                    return "Docker repair refused: could not verify the state of all containers reported by Docker.";
                var active = rows.Where(row => !row.StartsWith("dead ", StringComparison.Ordinal) && !row.StartsWith("exited ", StringComparison.Ordinal)).ToArray();
                if (active.Length > 0)
                    return "Docker repair refused: stop these containers through their owners before a restart: " + string.Join(", ", active);
            }

            await RunAsync(["desktop", "restart", "--timeout", "90"], timeout: 100);
            for (var n = 0; n < 3; n++)
            {
                error = await DockerQaPreflight.CheckAsync(commands, root, ct, context: "desktop-linux");
                if (error is null) return null;
                if (n < 2) await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            return "Docker Desktop was restarted once but storage is not ready. No reset or data deletion was attempted.\n" + error;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "Docker repair did not complete: " + ex.Message;
        }

        async Task<string> RunAsync(string[] args, int timeout = 15)
        {
            ct.ThrowIfCancellationRequested();
            var result = await commands.RunAsync(new("docker", args, TimeoutSeconds: timeout), root, ct);
            if (result.ExitCode != 0) throw new IOException($"Docker {args[0]} exited {result.ExitCode}: {result.Output.Trim()}");
            return result.Output.Trim();
        }
    }
}
