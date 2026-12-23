using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class DeploymentReviewProgressTests
{
    [Fact]
    public async Task RewordedRejectionsOfOneCandidateStopBeforeAThirdRunAndKeepTheTicket()
    {
        using var f = new Fixture();
        int reviews = 0;
        f.Agents.OnRun = request =>
        {
            if (request is not { Role: AgentRole.Reviewer, TaskId: "deployment" })
                return Task.FromResult(f.Agents.Default(request));
            Assert.Contains("\"artifactEvidence\"", request.Prompt);
            Assert.Contains("\"forbiddenStageEntries\":0", request.Prompt);
            return Task.FromResult(new AgentResult { Summary = "Still missing the login check " + ++reviews, Approved = false });
        };
        var host = new FactoryOrchestrator(f.Store, new FactoryOptions { MaxSprints = 4 }, f.Agents, f.Commands);
        var state = await host.StartAsync("proj1", true);
        Assert.Equal(2, reviews);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal(2, state.Deployment.IdenticalReviewRejections);
        Assert.NotNull(state.Deployment.ReworkWorkspace);
        Assert.Equal(BugStatus.Open, Assert.Single(state.Bugs).Status);
        Assert.Contains("dwukrotnie", state.Error);
        f.Agents.OnRun = null;
        var completed = await host.StartAsync("proj1", true, true);
        Assert.Equal(ProjectStatus.Completed, completed.Status);
        Assert.Null(completed.Deployment.RejectedCandidateHash);
        Assert.Equal(BugStatus.Resolved, Assert.Single(completed.Bugs).Status);
    }

    [Fact]
    public void RecheckIsAllowedOnceAndRejectionsSurviveRestartWithoutChangingTheCheckpoint()
    {
        var stage = new DeploymentStage { ReworkWorkspace = "attempt-70-original" };
        Assert.False(DeploymentReviewProgress.RequiresChange(stage, "A"));
        DeploymentReviewProgress.RecordRejection(stage, "A");
        Assert.False(DeploymentReviewProgress.RequiresChange(stage, "A"));
        DeploymentReviewProgress.RecordRejection(stage, "A");

        stage = Json.Parse<DeploymentStage>(Json.Serialize(stage));
        Assert.True(DeploymentReviewProgress.RequiresChange(stage, "A"));
        Assert.False(DeploymentReviewProgress.RequiresChange(stage, "B"));
        DeploymentReviewProgress.RecordRejection(stage, "B");
        Assert.Equal(1, stage.IdenticalReviewRejections);
        Assert.False(DeploymentReviewProgress.RequiresChange(stage, "B"));
        DeploymentReviewProgress.RecordRejection(stage, "B");
        Assert.True(DeploymentReviewProgress.RequiresChange(stage, "B"));
        DeploymentReviewProgress.Clear(stage);
        Assert.False(DeploymentReviewProgress.RequiresChange(stage, "B"));
        Assert.Null(stage.RejectedCandidateHash);
        Assert.Equal(0, stage.IdenticalReviewRejections);
        Assert.Equal("attempt-70-original", stage.ReworkWorkspace);
    }

    [Fact]
    public void RestoredFilesInDifferentOrderIgnoreGeneratedReportsAndBuildOutput()
    {
        using var f = new Fixture();
        var original = Path.Combine(f.Store.Root, "attempt-01");
        var restored = Path.Combine(f.Store.Root, "attempt-02");
        Write(original, "docs/run.md", "Instructions");
        Write(original, "scripts/start.sh", "start");
        Write(restored, "scripts/start.sh", "start");
        Write(restored, "docs/run.md", "Instructions");
        Write(restored, "docs/summary-sprint72.md", "new report");
        Write(restored, "docs/sprints/sprint-0072.json", "{}");
        Write(restored, "docs/tasks/bugs/bug-0013.md", "review findings");
        Write(restored, FitnessEngine.ReportPath, "new measurements");
        Write(restored, CodeQualityEngine.ReportPath, "updated timestamp");
        Write(restored, "src/backend/obj/built.dll", "output");
        Write(restored, "src/frontend/node_modules/package/index.js", "dependency");
        Assert.Equal(DeploymentReviewProgress.Fingerprint(original, new()),
            DeploymentReviewProgress.Fingerprint(restored, new()));
    }

    [Theory]
    [InlineData("docs/run.md")]
    [InlineData("scripts/verify-launch.mjs")]
    [InlineData("src/backend/Program.cs")]
    [InlineData("tests/backend/Example.Tests.csproj")]
    public void ContentOrPathChangesAllowAnotherReview(string path)
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        Write(root, path, "before");
        var before = DeploymentReviewProgress.Fingerprint(root, new());
        Write(root, path, "after");
        var after = DeploymentReviewProgress.Fingerprint(root, new());
        Assert.NotEqual(before, after);
        File.Move(Path.Combine(root, path), Path.Combine(root, path + ".renamed"));
        Assert.NotEqual(after, DeploymentReviewProgress.Fingerprint(root, new()));
    }

    [Fact]
    public void ChangedServiceDeclarationCountsAsProgressWithoutEditingFiles()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var plan = new LocalDeployment
        {
            Services = [new("backend", new("dotnet", ["run"]), "http://127.0.0.1:5000/api/wrong")]
        };
        var before = DeploymentReviewProgress.Fingerprint(root, plan);
        plan.Services[0] = plan.Services[0] with { HealthUrl = "http://127.0.0.1:5000/api/health" };
        Assert.NotEqual(before, DeploymentReviewProgress.Fingerprint(root, plan));
    }

    private static void Write(string root, string path, string value)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, value);
    }
}
