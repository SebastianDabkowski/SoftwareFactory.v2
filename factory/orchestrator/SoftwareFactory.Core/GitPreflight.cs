namespace SoftwareFactory.Core;

public static class GitPreflight
{
    private const string Requirement = "Install Git 2.38 or newer on PATH for worktrees and git merge-tree --write-tree.";

    public static async Task<string> CheckAsync(ICommandRunner commands, string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CommandResult result;
        try
        {
            result = await commands.RunAsync(new("git", ["--version"], TimeoutSeconds: 15), root, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            throw new InvalidOperationException(Requirement, ex);
        }

        var line = result.Output.Trim().Split('\n', 2)[0].TrimEnd();
        const string prefix = "git version ";
        // Git for Windows and Apple Git add vendor-specific suffixes after the patch level.
        var fields = line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..].Split('.', 3) : [];
        if (result.ExitCode != 0 || fields.Length < 2 || !int.TryParse(fields[0], out var major)
            || !int.TryParse(fields[1], out var minor) || major < 2 || major == 2 && minor < 38)
            throw new InvalidOperationException($"Could not verify a supported Git version. {Requirement}");
        return line;
    }
}
