using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class RuntimeSupervisorTests
{
    [Fact]
    public async Task RealRuntimeRecordsLogsCreatesTicketWithFakeAnalystAndStopsOnlyItsOwnSession()
    {
        using var f = new Fixture();
        var port = Prepare(f, "logged-error");
        f.Agents.OnRun = request =>
        {
            Assert.Equal(AgentRole.LogAnalyst, request.Role);
            using var input = JsonDocument.Parse(request.Prompt[(request.Prompt.IndexOf("\n{", StringComparison.Ordinal) + 1)..]);
            var line = input.RootElement.GetProperty("logs").EnumerateArray().First(l => l.GetProperty("suspicious").GetBoolean());
            return Task.FromResult(new AgentResult { LogReview = new() { Analysis = "Test double triage of actual service stderr.",
                Findings = [new() { TaskId = "task-101", Description = "Observed fixture error; reproduce before asserting root cause.", EvidenceIds = [line.GetProperty("id").GetString()!] }] } });
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new LocalApplicationHost(f.Store, runtimeOptions: new FactoryOptions { LogAnalysisIntervalSeconds = 1 }, logAgents: f.Agents);
        var run = host.RunAsync("proj1", deadline.Token);
        try
        {
            await WaitAsync(() => f.Store.Load("proj1").Bugs.Count > 0);
            var state = f.Store.Load("proj1");
            Assert.Equal(RuntimeStatus.Running, state.Runtime.Status);
            Assert.Equal(AgentRole.LogAnalyst, Assert.Single(state.Bugs).ReportedBy);
            Assert.Equal(WorkStatus.Done, state.Plan!.Tasks[0].Status);
            using var http = new HttpClient();
            Assert.Contains("true", await http.GetStringAsync($"http://127.0.0.1:{port}/"));
            Assert.Contains(RuntimeLogArchive.Recent(f.Store, "proj1", state.Runtime.SessionId!), l => l.Suspicious);
            FactoryStore.AtomicWrite(RuntimeControl.StopPath(f.Store, "proj1", "other-session"), "other-session");
            await Task.Delay(400);
            Assert.False(run.IsCompleted); // a different session's request cannot stop this host
            RuntimeControl.RequestStop(f.Store, "proj1");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        finally
        {
            deadline.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
        Assert.Equal(RuntimeStatus.Stopped, f.Store.Load("proj1").Runtime.Status);
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(); // port was actually released
    }

    [Fact]
    public void StaleSupervisorPidCannotTargetAReusedProcess()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Runtime = new() { SessionId = "stale-session", Status = RuntimeStatus.Running,
            SupervisorProcessId = Environment.ProcessId, SupervisorStartedAt = DateTimeOffset.UnixEpoch };
        f.Store.Save(state);
        Assert.False(RuntimeControl.SupervisorAlive(state.Runtime));
        Assert.Throws<InvalidOperationException>(() => RuntimeControl.RequestStop(f.Store, "proj1"));
        Assert.False(File.Exists(RuntimeControl.StopPath(f.Store, "proj1", "stale-session")));
    }

    [Fact]
    public async Task StopRemainsResponsiveDuringSlowAnalysisAndDoesNotResolveTickets()
    {
        using var f = new Fixture();
        Prepare(f, "logged-error");
        var agents = new WaitingAnalyst();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = new LocalApplicationHost(f.Store, runtimeOptions: new FactoryOptions(), logAgents: agents).RunAsync("proj1", deadline.Token);
        try
        {
            await agents.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(RuntimeStatus.Running, f.Store.Load("proj1").Runtime.Status);
            var watch = Stopwatch.StartNew();
            RuntimeControl.RequestStop(f.Store, "proj1");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Empty(f.Store.Load("proj1").Bugs);
            Assert.Equal(1, agents.Calls);
        }
        finally
        {
            deadline.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    internal static int Prepare(Fixture f, string mode = "normal")
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.Deployment.Plan.Services = [new("test-server", new("node", [Path.Combine(AppContext.BaseDirectory, "FakeService.mjs"), port.ToString(), mode]), $"http://127.0.0.1:{port}/", 5)];
        foreach (var path in DeploymentValidator.RequiredFiles) FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), path), "Test fixture");
        f.Store.Save(state);
        return port;
    }

    internal static async Task WaitAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Fixture condition not reached.");
            await Task.Delay(100);
        }
    }
    private sealed class WaitingAnalyst : IAgentRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public async Task<AgentResult> RunAsync(AgentRequest request, EventJournal journal, CancellationToken cancellationToken)
        {
            Calls++; Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
