using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class StageRuntimeStateStoreTests
{
    [Fact]
    public void StageStateDoesNotModifyProjectStateAndCanBeUpdated()
    {
        using var fixture = new Fixture();
        var original = File.ReadAllText(fixture.Store.StatePath("proj1"));
        var store = new StageRuntimeStateStore(fixture.Store);
        Assert.Null(store.Read("proj1"));
        var service = new LocalService("frontend", new("node", ["app.js"]), "http://127.0.0.1:49111/");
        var state = new StageRuntimeState("proj1", new ApplicationRuntime { Status = RuntimeStatus.Running, Urls = [service.HealthUrl] }, [service]);
        using (fixture.Store.LockStageRuntime("proj1")) store.Save("proj1", state);
        Assert.Equal(RuntimeStatus.Running, store.Read("proj1")!.Runtime.Status);
        state.Runtime.Status = RuntimeStatus.Stopped;
        using (fixture.Store.LockStageRuntime("proj1")) store.Save("proj1", state);
        Assert.Equal(RuntimeStatus.Stopped, store.Read("proj1")!.Runtime.Status);
        Assert.Equal(original, File.ReadAllText(fixture.Store.StatePath("proj1")));
    }

    [Fact]
    public void RejectsMismatchedProjectAndUntrustedServiceUrl()
    {
        using var fixture = new Fixture();
        var store = new StageRuntimeStateStore(fixture.Store);
        Assert.Throws<InvalidDataException>(() => store.Save("proj1", new("other", new(), [])));
        var service = new LocalService("frontend", new("node", ["app.js"]), "http://example.com/");
        Assert.Throws<InvalidDataException>(() => store.Save("proj1", new("proj1", new(), [service])));
        Assert.Null(store.Read("proj1"));
    }
}
