using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class EnvironmentDataDirectoriesTests
{
    [Fact]
    public void StageUsesSeparateDirectoryAndLeavesExistingDevDataIntact()
    {
        using var fixture = new Fixture();
        var existing = FactoryStore.SafePath(fixture.Store.ProjectPath("proj1"), ".factory/data/items.db");
        FactoryStore.AtomicWrite(existing, "dev data");
        var dev = EnvironmentDataDirectories.GetOrCreate(fixture.Store, "proj1", FactoryEnvironment.Dev);
        var stage = EnvironmentDataDirectories.GetOrCreate(fixture.Store, "proj1", FactoryEnvironment.Stage);
        Assert.Equal(Path.GetDirectoryName(existing), dev);
        Assert.NotEqual(dev, stage);
        Assert.Equal("dev data", File.ReadAllText(existing));
        Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
        FactoryStore.AtomicWrite(Path.Combine(stage, "items.db"), "stage data");
        Assert.Equal("dev data", File.ReadAllText(existing));
        Assert.Equal(stage, EnvironmentDataDirectories.GetOrCreate(fixture.Store, "proj1", FactoryEnvironment.Stage));
        Assert.Equal("stage data", File.ReadAllText(Path.Combine(stage, "items.db")));
    }

    [Fact]
    public void UnknownEnvironmentIsRejected()
    {
        using var fixture = new Fixture();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EnvironmentDataDirectories.GetOrCreate(fixture.Store, "proj1", (FactoryEnvironment)99));
    }
}
