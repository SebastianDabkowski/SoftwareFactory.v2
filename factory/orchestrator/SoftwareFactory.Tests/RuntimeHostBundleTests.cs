using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class RuntimeHostBundleTests
{
    [Fact]
    public void CopiesDependenciesAndRolesToPrivateImmutableSessionFolder()
    {
        using var f = new Fixture();
        var source = Path.Combine(f.Store.Root, "mock build output with spaces");
        var session = RuntimeControl.DirectoryPath(f.Store, "proj1", "private-host-session");
        foreach (var name in new[] { "SoftwareFactory.Cli.dll", "SoftwareFactory.Cli.deps.json", "SoftwareFactory.Cli.runtimeconfig.json", "SoftwareFactory.Core.dll", "agents/loganalyst.md", "runtimes/native/library.txt" })
            FactoryStore.AtomicWrite(FactoryStore.SafePath(source, name), "initial " + name);
        var main = Path.Combine(source, "SoftwareFactory.Cli.dll");
        // Model Windows' mapped DLL behavior: read allowed, overwriting forbidden.
        using var sourceLock = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.Read);
        var copied = RuntimeHostBundle.Create(main, session);
        Assert.Equal(Path.Combine(session, "host", "SoftwareFactory.Cli.dll"), copied);
        Assert.Equal("initial SoftwareFactory.Cli.dll", File.ReadAllText(copied));
        Assert.True(File.Exists(Path.Combine(session, "host", "agents", "loganalyst.md")));
        Assert.True(File.Exists(Path.Combine(session, "host", "runtimes", "native", "library.txt")));
        FactoryStore.AtomicWrite(Path.Combine(source, "SoftwareFactory.Core.dll"), "new source build");
        Assert.Equal("initial SoftwareFactory.Core.dll", File.ReadAllText(Path.Combine(session, "host", "SoftwareFactory.Core.dll")));
        Assert.Throws<IOException>(() => RuntimeHostBundle.Create(main, session));
    }

    [Fact]
    public void IncompleteSourceDoesNotPublishAPartialHost()
    {
        using var f = new Fixture();
        var source = Path.Combine(f.Store.Root, "incomplete");
        var session = RuntimeControl.DirectoryPath(f.Store, "proj1", "incomplete-session");
        FactoryStore.AtomicWrite(Path.Combine(source, "SoftwareFactory.Cli.dll"), "not a full runtime");
        Assert.Throws<FileNotFoundException>(() => RuntimeHostBundle.Create(Path.Combine(source, "SoftwareFactory.Cli.dll"), session));
        Assert.False(Directory.Exists(Path.Combine(session, "host")));
    }
}
