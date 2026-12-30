using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ReleaseDatabaseTests
{
    [Theory]
    [InlineData(true, "0")]
    [InlineData(true, "1")]
    [InlineData(false, "0")]
    public async Task ReconnectOnlyToTheExactUnusedStageDatabase(bool sameVolume, string clients)
    {
        using var f = new Fixture();
        var id = new string('a', 64);
        string? volume = null, owner = null;
        var checkedAuth = false;
        f.Commands.OnRunWithEnvironment = (command, env) =>
        {
            var a = command.Arguments;
            if (a[0] == "volume" && a[1] == "inspect") return volume is null ? new(1, "No such volume") : new(0, owner!);
            if (a[0] == "volume" && a[1] == "create") { volume = a[^1]; owner = a[3].Split('=')[1]; return new(0, volume); }
            var name = "sf-runtime-pg-" + owner?.ToLowerInvariant();
            if (a[0] == "create") return new(1, "Conflict. The container name " + name + " is already in use.");
            if (a[0] == "inspect") return new(0, $"{id}|/{name}|postgres:17-alpine|true|{(sameVolume ? volume : "foreign")}:/var/lib/postgresql/data;|bridge");
            if (a[0] == "exec" && a.Contains("psql"))
            {
                checkedAuth = true;
                Assert.Equal(id, a[3]);
                Assert.False(string.IsNullOrEmpty(env?["PGPASSWORD"]));
                Assert.DoesNotContain(env!["PGPASSWORD"], Json.Serialize(a));
                return new(0, clients);
            }
            if (a[0] == "port") return new(0, "127.0.0.1:39188");
            return new(0, "ok");
        };
        using var lease = f.Store.LockStageRuntime("proj1");
        Task<DockerPostgresLease?> Open() => DockerPostgresLease.StartRuntimeAsync(new("ConnectionStrings__Release"),
            f.Store, "proj1", f.Commands, default, FactoryEnvironment.Stage);
        if (sameVolume && clients == "0")
        {
            await using var db = await Open();
            Assert.Equal(id, db!.ContainerId);
            Assert.Contains("Port=39188;", db.Environment["ConnectionStrings__Release"]);
            Assert.DoesNotContain(f.Commands.Calls, c => c.Arguments[0] == "start");
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(Open);
            Assert.DoesNotContain(f.Commands.Calls, c => c.Arguments[0] is "start" or "stop" or "rm");
        }
        Assert.Equal(sameVolume, checkedAuth);
        Assert.DoesNotContain(f.Commands.Calls, c => c.Arguments.Contains("--volumes"));
    }

    [Fact]
    public async Task ThreeEnvironmentsKeepIndependentVolumesAndCredentials()
    {
        using var f = new Fixture();
        var volumes = new Dictionary<string, string>();
        f.Commands.OnRun = (command, _) =>
        {
            var args = command.Arguments;
            if (args[1] == "inspect") return volumes.TryGetValue(args[^1], out var owner) ? new(0, owner) : new(1, "No such volume");
            Assert.Equal("create", args[1]);
            volumes.Add(args[^1], args[3].Split('=')[1]);
            return new(0, args[^1]);
        };
        var storage = new List<RuntimePostgresStorage>();
        foreach (var target in Enum.GetValues<FactoryEnvironment>())
        {
            var data = await RuntimePostgresStorage.GetAsync(f.Store, "proj1", new("ConnectionStrings__App"), f.Commands, default, target);
            Assert.Equal(data, await RuntimePostgresStorage.GetAsync(f.Store, "proj1", new("ConnectionStrings__App"), f.Commands, default, target));
            storage.Add(data);
        }
        Assert.Equal(3, volumes.Count);
        Assert.Equal(3, storage.Select(s => s.Password).Distinct().Count());
        var stage = new StageAdminCredentialStore(f.Store).GetOrCreate("proj1");
        var prod = new StageAdminCredentialStore(f.Store, FactoryEnvironment.Production).GetOrCreate("proj1");
        Assert.NotEqual(stage.Login, prod.Login);
        Assert.NotEqual(stage.Password, prod.Password);
    }
}
