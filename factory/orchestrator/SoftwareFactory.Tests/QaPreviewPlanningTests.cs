using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPreviewPlanningTests
{
    [Theory]
    [InlineData("", "Agent response requires summary and messages.")]
    [InlineData("Preview plan.", "Deployment needs 1-5 foreground services.")]
    public async Task PreviewPlanningUsesSeparateReadOnlyContractAndKeepsValidation(string summary, string error)
    {
        using var f = new Fixture();
        var frontend = FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "src/frontend");
        FactoryStore.AtomicWrite(Path.Combine(frontend, "package.json"), """{"devDependencies":{"vite":"6.0.0"}}""");
        FactoryStore.AtomicWrite(Path.Combine(frontend, "package-lock.json"), """{"lockfileVersion":3,"packages":{"":{"devDependencies":{"vite":"6.0.0"}},"node_modules/vite":{"version":"6.0.0"}}}""");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "node_modules/vite/bin/vite.js"), "installed entry");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(frontend, "dist/index.html"), "built asset");
        f.Plan.Tasks[0].AcceptanceCriteria.Add("Use /app/proj1/dev/ for browser QA.");
        var options = new FactoryOptions { PublicAppOrigin = "http://127.0.0.1" };
        var factory = new FactoryOrchestrator(f.Store, options, f.Agents, f.Commands);
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Deployer
            ? new AgentResult { Status = "complete", Summary = summary, Messages = [], Deployment = new LocalDeployment() }
            : f.Agents.Default(r));

        await factory.PlanAsync("proj1");
        var state = await factory.RunAsync("proj1", true);

        var request = Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Deployer);
        Assert.Equal("qa-preview-planning", request.Purpose);
        Assert.Contains("READ_ONLY_CONSULTATION", request.Instructions);
        Assert.Contains("non-empty summary", request.Instructions);
        Assert.Contains("messages=[]", request.Instructions);
        Assert.Contains("\"run\", \"--project\"", request.Prompt);
        Assert.Contains("relative argument paths resolve from workingDirectory", request.Prompt);
        var candidate = FactoryStore.SafePath(request.WorkingDirectory, "src/frontend");
        Assert.True(File.Exists(Path.Combine(candidate, "package.json")));
        Assert.True(File.Exists(Path.Combine(candidate, "package-lock.json")));
        Assert.False(Directory.Exists(Path.Combine(candidate, "node_modules")));
        Assert.False(Directory.Exists(Path.Combine(candidate, "dist")));
        Assert.Contains("package-lock.json or npm-shrinkwrap.json", request.Prompt);
        Assert.Contains("missing node_modules and dist do not block planning", request.Prompt);
        Assert.Contains("After plan validation the host restores missing Vite dependencies with npm ci --include=dev --ignore-scripts", request.Prompt);
        Assert.DoesNotContain("Test role Deployer", request.Instructions);
        Assert.Single(f.Commands.Calls);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        Assert.Equal("Cannot prepare temporary QA preview: " + error, Assert.Single(state.Plan!.Tasks).Error);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role is AgentRole.Qa or AgentRole.Reviewer);
    }

    [Theory]
    [InlineData("dotnet", "Backend.csproj")]
    [InlineData("dotnet.exe", "src/backend/Backend.csproj")]
    public void PreviewRejectsDotnetWithBareProjectFile(string executable, string project)
    {
        var plan = new LocalDeployment
        {
            Services = [new("backend", new(executable, [project, "--urls", "http://127.0.0.1:5080"]), "http://127.0.0.1:5080/health")]
        };

        var error = Assert.Throws<InvalidDataException>(() => DeploymentValidator.ValidatePreview(plan));
        Assert.Contains("dotnet run --project", error.Message);
    }

    [Fact]
    public void PreviewAcceptsDotnetRunAndCompiledDll()
    {
        var plan = new LocalDeployment
        {
            Services =
            [
                new("backend", new("dotnet", ["run", "--project", "Backend.csproj", "--no-launch-profile", "--", "--urls", "http://127.0.0.1:5080"], "src/backend"), "http://127.0.0.1:5080/health"),
                new("api", new("dotnet", ["Api.dll", "--urls", "http://127.0.0.1:5081"]), "http://127.0.0.1:5081/health")
            ]
        };

        DeploymentValidator.ValidatePreview(plan);
    }
}
