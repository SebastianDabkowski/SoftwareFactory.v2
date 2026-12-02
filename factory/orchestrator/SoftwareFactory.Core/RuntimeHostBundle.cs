namespace SoftwareFactory.Core;

/// <summary>Private runtime files per session, so a supervisor never locks the factory build output.</summary>
public static class RuntimeHostBundle
{
    public static string Create(string cliAssembly, string sessionDirectory)
    {
        var source = Path.GetDirectoryName(Path.GetFullPath(cliAssembly))!;
        var main = Path.GetFileName(cliAssembly);
        var stem = Path.GetFileNameWithoutExtension(main);
        foreach (var name in new[] { main, stem + ".deps.json", stem + ".runtimeconfig.json", "SoftwareFactory.Core.dll" })
            if (!File.Exists(FactoryStore.SafePath(source, name)))
                throw new FileNotFoundException($"Incomplete factory runtime bundle: {name}");
        Directory.CreateDirectory(sessionDirectory);
        var destination = FactoryStore.SafePath(sessionDirectory, "host");
        if (Directory.Exists(destination)) throw new IOException("Runtime host bundle already exists; refusing to overwrite a session's loaded binaries.");
        var staging = FactoryStore.SafePath(sessionDirectory, ".host-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            Copy(source, staging, ".");
            Directory.Move(staging, destination);
            return FactoryStore.SafePath(destination, main);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }

    private static void Copy(string source, string destination, string relative)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(FactoryStore.SafePath(source, relative)))
        {
            var name = Path.GetRelativePath(source, entry).Replace('\\', '/');
            var safeSource = FactoryStore.SafePath(source, name); // reject junctions/symlinks BEFORE recursing
            var target = FactoryStore.SafePath(destination, name);
            if (Directory.Exists(safeSource)) { Directory.CreateDirectory(target); Copy(source, destination, name); }
            else File.Copy(safeSource, target, overwrite: false);
        }
    }
}
