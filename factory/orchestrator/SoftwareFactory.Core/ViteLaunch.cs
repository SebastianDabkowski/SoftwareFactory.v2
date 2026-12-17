namespace SoftwareFactory.Core;

internal static class ViteLaunch
{
    internal const string Entry = "node_modules/vite/bin/vite.js";

    // Match the Node entry point only. Preloads, eval strings and arguments to a
    // different script are not a reason to run npm or accept a stage URL path.
    internal static bool Matches(CommandSpec command)
    {
        var executable = Path.GetFileName(command.FileName.Replace('\\', '/'));
        if (!executable.Equals("node", StringComparison.OrdinalIgnoreCase)
            && !executable.Equals("node.exe", StringComparison.OrdinalIgnoreCase)) return false;

        var args = command.Arguments;
        var index = 0;
        while (index < args.Length)
        {
            var arg = args[index];
            if (arg == "--") { index++; break; }
            if (!arg.StartsWith('-')) break;
            index++;
            if (arg is "--no-warnings" or "--trace-warnings" or "--enable-source-maps"
                or "--preserve-symlinks" or "--preserve-symlinks-main" or "--no-deprecation") continue;

            var equals = arg.IndexOf('=');
            var option = equals < 0 ? arg : arg[..equals];
            if (option is not ("--env-file" or "--env-file-if-exists" or "--require" or "-r"
                or "--import" or "--loader" or "--experimental-loader" or "--conditions" or "-C"
                or "--max-old-space-size" or "--stack-trace-limit")) return false;
            if (equals >= 0)
            {
                if (equals == arg.Length - 1) return false;
            }
            else if (index >= args.Length || string.IsNullOrWhiteSpace(args[index++])) return false;
        }
        return index < args.Length && args[index].Replace('\\', '/') is Entry or "./" + Entry;
    }

    internal static bool CanRestore(string directory) =>
        File.Exists(FactoryStore.SafePath(directory, "package.json"))
        && (File.Exists(FactoryStore.SafePath(directory, "package-lock.json"))
            || File.Exists(FactoryStore.SafePath(directory, "npm-shrinkwrap.json")));
}
