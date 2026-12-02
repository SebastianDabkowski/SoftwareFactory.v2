using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SoftwareFactory.Core;

public static class ProcessTools
{
    public static ProcessStartInfo StartInfo(string executable, IEnumerable<string> args, string directory)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment.Remove("CONTEXT7_API_KEY");
        info.Environment.Remove(ApplicationDataDirectory.EnvironmentKey);
        return info;
    }

    public static string FindExecutable(string name)
    {
        var directories = Path.IsPathRooted(name) || name.Contains('/') || name.Contains('\\')
            ? new[] { Directory.GetCurrentDirectory() }
            : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        var extensions = OperatingSystem.IsWindows() && !Path.HasExtension(name) ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
        foreach (var directory in directories)
            foreach (var extension in extensions)
            {
                var path = Path.GetFullPath(Path.Combine(directory.Trim('"'), name + extension));
                if (File.Exists(path)) return path;
            }
        throw new FileNotFoundException($"Executable not found: {name}");
    }

    public static ProcessStartInfo PiStartInfo(FactoryOptions options, string directory, IEnumerable<string> arguments)
    {
        string executable;
        string? cli = options.PiCliPath;
        if (cli is not null)
        {
            cli = Path.GetFullPath(cli);
            if (!File.Exists(cli)) throw new FileNotFoundException("Pi CLI JavaScript entrypoint not found.", cli);
            executable = options.NodeExecutable;
        }
        else
        {
            executable = FindExecutable(options.PiExecutable);
            if (OperatingSystem.IsWindows() && !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(executable)!;
                cli = new[] { Path.Combine(dir, "pi-launcher.js"),
                    Path.Combine(dir, "node_modules", "@earendil-works", "pi-coding-agent", "dist", "cli.js"),
                    Path.Combine(dir, "node_modules", "@badlogic", "pi-coding-agent", "dist", "cli.js") }.FirstOrDefault(File.Exists)
                    ?? throw new FileNotFoundException("Cannot resolve Windows Pi shim; configure piCliPath in factory.json.");
                executable = options.NodeExecutable;
            }
        }
        var info = StartInfo(executable, cli is null ? arguments : new[] { cli }.Concat(arguments), directory);
        info.RedirectStandardInput = true;
        info.StandardInputEncoding = new UTF8Encoding(false);
        info.Environment.Remove("SNYK_TOKEN");
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("PI_SESSION_", StringComparison.OrdinalIgnoreCase)
            || k is "PI_MODEL" or "PI_PROVIDER" or "PI_REASONING_LEVEL").ToArray()) info.Environment.Remove(key);
        return info;
    }

    public static async Task StopAsync(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        await process.WaitForExitAsync();
    }
}

public sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandResult> RunAsync(CommandSpec command, string root, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var directory = FactoryStore.SafePath(root, command.WorkingDirectory);
        var executable = ProcessTools.FindExecutable(command.FileName);
        IEnumerable<string> arguments = command.Arguments;
        // Do not pass model-generated arguments through cmd /c (shell injection).
        if (OperatingSystem.IsWindows() && Path.GetExtension(executable) is ".cmd" or ".bat")
        {
            if (Path.GetFileNameWithoutExtension(executable).Equals("npm", StringComparison.OrdinalIgnoreCase))
            {
                var cli = Path.Combine(Path.GetDirectoryName(executable)!, "node_modules", "npm", "bin", "npm-cli.js");
                if (!File.Exists(cli)) throw new FileNotFoundException("npm-cli.js not found next to npm.cmd.", cli);
                executable = ProcessTools.FindExecutable("node");
                arguments = new[] { cli }.Concat(arguments);
            }
            else throw new InvalidOperationException("Use an executable or explicit interpreter instead of .cmd/.bat verification commands.");
        }
        if (command.RequireCleanExit && !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Strict finite launch probes currently require Windows jobs or Linux setsid process groups.");
        using var scope = new VerificationProcessScope();
        var info = VerificationProcessScope.StartInfo(executable, arguments, directory);
        info.Environment.Remove("SNYK_TOKEN");
        if (environment is not null) foreach (var (key, value) in environment) info.Environment[key] = value;
        // Build servers must not outlive finite probes (and would otherwise be killed by our scope).
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["UseSharedCompilation"] = "false";
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new IOException("Verification process did not start.");
        try { scope.Attach(process); }
        catch { scope.Dispose(); await ProcessTools.StopAsync(process); throw; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
        // Drain both pipes continuously; structured results are parsed independently of diagnostic limits.
        var hostProbe = ServiceLaunchProbe.IsHostProbe(command);
        var prefix = hostProbe ? ServiceLaunchProbe.ResultPrefix : DeploymentValidator.IsLaunchHarness(command) ? "LAUNCH_RESULT " : null;
        var stdout = DrainAsync(process.StandardOutput, prefix);
        var stderr = DrainAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var until = Stopwatch.StartNew();
            while (scope.HasDescendants && until.Elapsed < TimeSpan.FromSeconds(2))
                await Task.Delay(50, timeout.Token);
            var leaked = scope.HasDescendants;
            scope.Dispose(); // also closes inherited pipes held by abandoned descendants
            await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
            var (standardOutput, structuredResult) = await stdout;
            var output = standardOutput + "\n" + (await stderr).Output;
            if (leaked) output += "\nFACTORY: verification left descendant processes alive; host forcibly cleaned up its owned scope. This is NOT proof of graceful wrapper cleanup.\n";
            var exitCode = leaked && command.RequireCleanExit ? 125 : process.ExitCode;
            if (hostProbe && exitCode == 0 && structuredResult is null)
            {
                exitCode = 1;
                output += "\nFACTORY: missing or oversized direct service probe result.\n";
            }
            return new CommandResult(exitCode, output)
            {
                LaunchResult = hostProbe ? null : structuredResult,
                ServiceProbeResult = hostProbe ? structuredResult : null
            };
        }
        catch (OperationCanceledException)
        {
            // Enumerate/kill the live parent's tree first (also catches descendants which
            // created a new Unix process group), then close our job/group as a backstop.
            try { await ProcessTools.StopAsync(process); }
            finally { scope.Dispose(); }
            try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { /* do not hang forever on an inherited pipe */ }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Verification timed out (including output/descendant cleanup): {command.FileName}");
        }
        finally
        {
            scope.Dispose();
            if (!process.HasExited) await ProcessTools.StopAsync(process);
        }
    }

    private static async Task<(string Output, JsonElement? StructuredResult)> DrainAsync(StreamReader reader, string? prefix = null)
    {
        const int outputLimit = 128 * 1024;
        const int lineLimit = 16 * 1024;
        var output = new StringBuilder();
        var buffer = new char[4096];
        var line = prefix is not null ? new StringBuilder() : null;
        var oversized = false;
        JsonElement? structuredResult = null;
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            if (output.Length < outputLimit) output.Append(buffer, 0, Math.Min(count, outputLimit - output.Length));
            if (line is null) continue;
            for (var start = 0; start < count;)
            {
                var newline = Array.IndexOf(buffer, '\n', start, count - start);
                var end = newline < 0 ? count : newline;
                if (!oversized && line.Length + end - start <= lineLimit) line.Append(buffer, start, end - start);
                else oversized = true;
                if (newline >= 0) FinishLine();
                start = newline < 0 ? count : newline + 1;
            }
        }
        if (line is { Length: > 0 }) FinishLine();
        return (output.ToString(), structuredResult);

        void FinishLine()
        {
            if (!oversized && prefix is not null && line!.Length > prefix.Length)
            {
                var text = line.ToString();
                if (text.StartsWith(prefix, StringComparison.Ordinal))
                {
                    try
                    {
                        var result = JsonSerializer.Deserialize<JsonElement>(text[prefix.Length..]);
                        if (result.ValueKind == JsonValueKind.Object) structuredResult = result;
                    }
                    catch (JsonException) { /* Malformed records are not structured evidence. */ }
                }
            }
            line!.Clear();
            oversized = false;
        }
    }
}
