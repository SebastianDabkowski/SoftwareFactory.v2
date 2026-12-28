using System.Diagnostics;
using System.Text;

namespace SoftwareFactory.Core;

// Every command targets the private project repository explicitly, even when the
// factory itself or an imported application is already inside a different checkout.
internal sealed class ProjectGit
{
    internal const string Main = "refs/heads/main";
    internal string DirectoryPath { get; }
    private readonly string source;

    internal ProjectGit(FactoryStore store, string project)
    {
        source = store.ProjectPath(project);
        DirectoryPath = FactoryStore.SafePath(source, ".factory/source.git");
    }

    internal string Synchronize(Dictionary<string, string> files, string project)
    {
        var initial = !File.Exists(FactoryStore.SafePath(DirectoryPath, "HEAD"));
        if (initial)
        {
            Directory.CreateDirectory(DirectoryPath);
            Run("init", "--bare", "--initial-branch=main", DirectoryPath);
        }
        // Keep byte hashes stable across platforms, including projects with their own attributes.
        var attributes = FactoryStore.SafePath(DirectoryPath, "info/attributes");
        const string policy = "* -text -crlf -filter -ident -working-tree-encoding !merge !eol\n";
        if (!File.Exists(attributes) || File.ReadAllText(attributes) != policy)
            FactoryStore.AtomicWrite(attributes, policy);
        var head = Text(Execute(["rev-parse", "--verify", "--quiet", Main], allowOne: true));
        var tree = WriteTree(source, files.Keys);
        if (head.Length > 0 && Run("rev-parse", head + "^{tree}") == tree) return head;
        var id = Commit(tree, head.Length == 0 ? $"Initialize {project} from accepted sources"
            : $"Synchronize accepted sources and project documents for {project}", head.Length == 0 ? [] : [head]);
        Advance(Main, id, head);
        return id;
    }

    // Populate a new index exclusively from host-validated source files. Never trust a
    // potentially modified worktree index or recurse into build, secret or metadata directories.
    internal string WriteTree(string root, IEnumerable<string> paths, string? admin = null)
    {
        var index = FactoryStore.SafePath(DirectoryPath, $"index-{Guid.NewGuid():N}");
        try
        {
            var list = string.Join('\0', paths);
            if (list.Length != 0)
                Execute(["add", "--force", "--pathspec-from-file=-", "--pathspec-file-nul"],
                    root, index, list + "\0");
            var tree = Text(Execute(["write-tree"], root, index));
            if (admin != null)
                File.Move(index, FactoryStore.SafePath(admin, "index"), overwrite: true);
            return tree;
        }
        finally { File.Delete(index); }
    }

    internal string Commit(string tree, string message, params string[] parents)
    {
        List<string> args = ["commit-tree", tree];
        foreach (var parent in parents) args.AddRange(["-p", parent]);
        return Text(Execute(args, input: message + "\n"));
    }

    internal void Advance(string reference, string id, string previous) =>
        Run("update-ref", reference, id, previous);

    internal string MergeTree(string main, string candidate, string? overlapping)
    {
        var output = Execute(["merge-tree", "--write-tree", "--name-only", main, candidate], allowOne: true);
        if (output.Code == 1) throw new ConcurrentEditException(overlapping ?? "a shared file");
        return Text(output);
    }

    internal byte[] Blob(string tree, string path) => Execute(["cat-file", "blob", tree + ":" + path]).Bytes;
    internal string Run(params string[] args) => Text(Execute(args));
    private static string Text((int Code, byte[] Bytes) result) => Encoding.UTF8.GetString(result.Bytes).TrimEnd('\n','\r');

    private (int Code, byte[] Bytes) Execute(IReadOnlyList<string> args, string? root = null,
        string? index = null, string? input = null, bool allowOne = false)
    {
        var info = new ProcessStartInfo(ProcessTools.FindExecutable("git"))
        {
            WorkingDirectory = root ?? DirectoryPath, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        info.Environment["GIT_AUTHOR_NAME"] = info.Environment["GIT_COMMITTER_NAME"] = "Software Factory";
        info.Environment["GIT_AUTHOR_EMAIL"] = info.Environment["GIT_COMMITTER_EMAIL"] = "factory@localhost";
        if (index != null) info.Environment["GIT_INDEX_FILE"] = index;
        foreach (var setting in new[] { "core.autocrlf=false", "core.longpaths=true", "merge.renames=false", "gc.auto=0" })
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(setting);
        }
        info.ArgumentList.Add("--git-dir=" + DirectoryPath);
        if (root != null) info.ArgumentList.Add("--work-tree=" + root);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var git = Process.Start(info) ?? throw new IOException("Cannot start Git.");
        using var buffer = new MemoryStream();
        var output = git.StandardOutput.BaseStream.CopyToAsync(buffer);
        var error = git.StandardError.ReadToEndAsync();
        var write = SendInputAsync();
        if (!git.WaitForExit(120_000))
        {
            git.Kill(entireProcessTree: true);
            throw new IOException($"Git {args[0]} timed out.");
        }
        output.GetAwaiter().GetResult();
        var diagnostic = error.GetAwaiter().GetResult().Trim();
        if (git.ExitCode != 0 && !(allowOne && git.ExitCode == 1))
            throw new IOException($"Git {args[0]} failed ({git.ExitCode}): {diagnostic[..Math.Min(1200, diagnostic.Length)]}");
        write.GetAwaiter().GetResult();
        return (git.ExitCode, buffer.ToArray());

        async Task SendInputAsync()
        {
            using var writer = git.StandardInput;
            if (input != null) await writer.WriteAsync(input).ConfigureAwait(false);
        }
    }
}
