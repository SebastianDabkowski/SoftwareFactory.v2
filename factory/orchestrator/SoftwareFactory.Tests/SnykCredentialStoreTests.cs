using System.Text;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class SnykCredentialStoreTests
{
    [Fact]
    public void ReplacesAndRemovesCredentialWithoutPublishingItsValue()
    {
        using var f = new Fixture();
        var credentials = new SnykCredentialStore(f.Store);
        var token = "fixture-secret-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(f.Store.Root, ".secrets", "snyk-token");
        credentials.RemoveToken();
        Assert.False(credentials.GetStatus().Saved);
        Assert.Throws<ArgumentException>(() => credentials.SaveToken("not a token"));
        credentials.SaveToken(token);
        Assert.True(credentials.GetStatus().SavedReadable);
        Assert.DoesNotContain(token, Json.Serialize(credentials.GetStatus()));
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain(token, Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(path)!));
        }
        credentials.SaveToken("replacement-" + Guid.NewGuid().ToString("N"));
        Assert.True(credentials.GetStatus().SavedReadable);
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!));
        credentials.RemoveToken();
        Assert.False(credentials.GetStatus().Saved);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task StandaloneQualityUsesFactoryTokenInBothProjectsOnlyAsSnykEnvironment()
    {
        using var f = new Fixture();
        f.Store.CreateProject("proj2", "Another project in the same factory");
        var credentials = new SnykCredentialStore(f.Store);
        var token = "fixture-secret-" + Guid.NewGuid().ToString("N");
        credentials.SaveToken(token);
        var fromEnvironment = Environment.GetEnvironmentVariable("SNYK_TOKEN");
        var effective = string.IsNullOrEmpty(fromEnvironment) ? token : fromEnvironment;
        int calls = 0;
        f.Commands.OnRunWithEnvironment = (command, env) =>
        {
            calls++;
            Assert.True(env is not null && env.TryGetValue("SNYK_TOKEN", out var sent) && sent == effective);
            Assert.DoesNotContain(command.Arguments, a => a.Contains(effective, StringComparison.Ordinal));
            return new(2, "simulated scanner failure; internal debug value = " + effective);
        };
        var options = new FactoryOptions { CodeQuality = new() { Enabled = true, AgentEnabled = false, SnykMode = SnykMode.Report, SnykExecutable = "dotnet" } };
        var orchestrator = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        foreach (var project in new[] { "proj1", "proj2" })
        {
            var result = await orchestrator.ReportCodeQualityAsync(project, true);
            Assert.Equal("error", result.Snyk.Status);
            Assert.DoesNotContain("internal debug value", Json.Serialize(result));
            Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(f.Store.ProjectPath(project), CodeQualityEngine.JsonPath)));
            Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(f.Store.HistoryPath(project), "events.jsonl")));
        }
        Assert.Equal(2, calls);
    }

    [Fact]
    public void DamagedCredentialIsReportedWithoutItsContents()
    {
        using var f = new Fixture();
        var credentials = new SnykCredentialStore(f.Store);
        credentials.SaveToken("fixture-credential");
        var path = Path.Combine(f.Store.Root, ".secrets", "snyk-token");
        File.WriteAllBytes(path, [0, 9, 10]);
        var status = credentials.GetStatus();
        Assert.True(status.Saved);
        Assert.False(status.SavedReadable);
        Assert.Equal(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SNYK_TOKEN")) ? "unreadable" : "environment", status.Source);
    }
}
