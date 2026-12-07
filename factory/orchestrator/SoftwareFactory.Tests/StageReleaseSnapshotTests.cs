using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class StageReleaseSnapshotTests
{
    [Fact]
    public void SnapshotKeepsAcceptedSourcesIndependentOfLaterDevelopment()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        var source = FactoryStore.SafePath(root, "src/app.txt");
        FactoryStore.AtomicWrite(source, "accepted version");
        var state = fixture.Store.Load("proj1");
        state.Plan = fixture.Plan;
        foreach (var task in state.Plan.Tasks) task.Status = WorkStatus.Done;
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        state.ApplicationVersion.Fingerprint = SprintReports.SourceFingerprint(root);
        state.ApplicationVersion.Version = "0.1.1";

        var release = StageReleaseSnapshots.Create(fixture.Store, state);
        Assert.Equal(release, StageReleaseSnapshots.Read(fixture.Store, "proj1", release.Id));
        var savedPlan = StageReleaseSnapshots.ReadPlan(fixture.Store, "proj1", release.Id);
        Assert.Equal("http://127.0.0.1:18100/", Assert.Single(savedPlan.Services).HealthUrl);
        state.Deployment.Plan.StageServices.Clear();
        Assert.Equal("http://127.0.0.1:18100/", Assert.Single(StageReleaseSnapshots.ReadPlan(fixture.Store, "proj1", release.Id).Services).HealthUrl);
        FactoryStore.AtomicWrite(source, "development version");
        Assert.Equal("accepted version", File.ReadAllText(FactoryStore.SafePath(release.SourcePath, "src/app.txt")));
        Assert.Equal("0.1.1", release.Version);
        Assert.False(Directory.Exists(Path.Combine(release.SourcePath, ".factory")));
        Assert.Throws<InvalidOperationException>(() => StageReleaseSnapshots.Create(fixture.Store, state));
    }

    [Fact]
    public void StagePlanRequiresSeparateValidServices()
    {
        var deployment = FakeAgents.TestDeployment();
        deployment.StageServices.Clear();
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.StagePlan(deployment));
        deployment.StageServices = [deployment.Services[0]];
        Assert.Throws<InvalidDataException>(() => DeploymentValidator.StagePlan(deployment));
    }

    [Fact]
    public void OpenTasksOrBugsPreventSnapshotCreation()
    {
        using var fixture = new Fixture();
        var state = fixture.Store.Load("proj1");
        state.Plan = fixture.Plan;
        state.Status = ProjectStatus.Completed;
        state.Deployment.Status = WorkStatus.Done;
        state.Deployment.Plan = FakeAgents.TestDeployment();
        Assert.Throws<InvalidOperationException>(() => StageReleaseSnapshots.Create(fixture.Store, state));
        state.Plan.Tasks[0].Status = WorkStatus.Done;
        state.Bugs.Add(new BugTicket { Id = "bug-0001", TaskId = state.Plan.Tasks[0].Id, Status = BugStatus.Open });
        Assert.Throws<InvalidOperationException>(() => StageReleaseSnapshots.Create(fixture.Store, state));
    }
}
