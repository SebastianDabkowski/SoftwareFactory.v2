using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class GitPreflightTests
{
    [Theory]
    [InlineData("git version 2.38.0")]
    [InlineData("git version 2.53.0.windows.3")]
    [InlineData("git version 2.39.5 (Apple Git-154)")]
    [InlineData("git version 3.0.0")]
    public async Task DoctorAcceptsSupportedGitVersionsWithoutTouchingRepositories(string version)
    {
        var commands = new FakeCommands { OnRun = (_, _) => new(0, version + "\r\n") };
        Assert.Equal(version, await GitPreflight.CheckAsync(commands, ".", default));
        var command = Assert.Single(commands.Calls);
        Assert.Equal("git", command.FileName);
        Assert.Equal("--version", Assert.Single(command.Arguments));
    }

    [Theory]
    [InlineData(0, "git version 2.37.9")]
    [InlineData(0, "git version 2.9.9")]
    [InlineData(0, "unknown")]
    [InlineData(1, "git version 2.42.0")]
    [InlineData(0, null)]
    public async Task DoctorReportsGitRequirementIfUnsupportedOrMissing(int exitCode, string? output)
    {
        var commands = new FakeCommands
        {
            OnRun = (_, _) => output is null ? throw new FileNotFoundException() : new(exitCode, output)
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GitPreflight.CheckAsync(commands, ".", default));
        Assert.Contains("Git 2.38", error.Message);
    }
}
