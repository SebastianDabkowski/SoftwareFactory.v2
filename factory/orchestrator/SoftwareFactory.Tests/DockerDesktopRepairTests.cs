using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DockerDesktopRepairTests
{
    private const string ReadOnly = "containerd: write meta.db: read-only file system";
    private static readonly string DeadId = new('a', 64);
    private static readonly string ActiveId = new('b', 64);

    [Fact]
    public async Task ActiveContainerPreventsAnyRestart()
    {
        using var f = new Fixture();
        f.Commands.OnRun = (command, _) => command.Arguments[0] switch
        {
            "--context" when command.Arguments[2] == "run" => new(125, ReadOnly),
            "--context" when command.Arguments[2] == "rm" => new(1, "No such container"),
            "context" => Context(command.Arguments[1]),
            "--context" when command.Arguments[2] == "ps" => new(0, $"{DeadId}\n{ActiveId}\n"),
            "--context" when command.Arguments[2] == "container" => new(0, "dead /stale-probe\nrunning /other-project\n"),
            _ => throw new InvalidOperationException("Unexpected Docker command")
        };

        var error = await DockerDesktopRepair.CheckAndRepairAsync(f.Commands, f.Store.Root, null, default);

        Assert.Contains("stop these containers through their owners", error);
        Assert.Contains("/other-project", error);
        Assert.DoesNotContain("/stale-probe", error);
        Assert.DoesNotContain(f.Commands.Calls, c => c.Arguments[0] == "desktop");
    }

    [Fact]
    public async Task LocalEngineWithoutLiveContainersRestartsOnceThenProvesWriteRecovery()
    {
        using var f = new Fixture();
        var restarted = false;
        f.Commands.OnRun = (command, _) => command.Arguments[0] switch
        {
            "--context" when command.Arguments[2] == "run" => new(0, ""),
            "--context" when command.Arguments[2] == "rm" => restarted ? new(0, "") : new(1, ReadOnly),
            "context" => Context(command.Arguments[1]),
            "--context" when command.Arguments[2] == "ps" => new(0, DeadId),
            "--context" when command.Arguments[2] == "container" => new(0, "dead /stale-probe"),
            "desktop" => Restart(command),
            _ => throw new InvalidOperationException("Unexpected Docker command")
        };

        var error = await DockerDesktopRepair.CheckAndRepairAsync(f.Commands, f.Store.Root, null, default);

        Assert.Null(error);
        Assert.True(restarted);
        Assert.Single(f.Commands.Calls, c => c.Arguments[0] == "desktop");
        Assert.Equal(new[] { "--context", "desktop-linux", "rm" }, f.Commands.Calls.Last().Arguments.Take(3));

        CommandResult Restart(CommandSpec command)
        {
            Assert.Equal(new[] { "desktop", "restart", "--timeout", "90" }, command.Arguments);
            restarted = true;
            return new(0, "");
        }
    }

    [Fact]
    public async Task ExplicitDockerHostCannotTriggerLocalRestart()
    {
        using var f = new Fixture();

        var error = await DockerDesktopRepair.CheckAndRepairAsync(f.Commands, f.Store.Root, "ssh://remote", default);

        Assert.Contains("DOCKER_HOST is set", error);
        Assert.Empty(f.Commands.Calls);
    }

    private static CommandResult Context(string subcommand) => new(0,
        subcommand == "show" ? "desktop-linux" : "npipe:////./pipe/dockerDesktopLinuxEngine");
}
