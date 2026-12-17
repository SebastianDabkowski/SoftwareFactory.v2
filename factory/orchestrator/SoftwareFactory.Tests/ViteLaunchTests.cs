using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ViteLaunchTests
{
    private const string Vite = "node_modules/vite/bin/vite.js";
    private const string Env = "../../scripts/dev.env";

    [Theory]
    [InlineData("node", Vite, true)]
    [InlineData("node", "--env-file=../../scripts/dev.env " + Vite, true)]
    [InlineData("node.exe", "--env-file ../../scripts/dev.env ./" + Vite, true)]
    [InlineData("node", @"--no-warnings --env-file=dev.env -- .\node_modules\vite\bin\vite.js", true)]
    [InlineData("node", "--require helper.cjs --import=shim.mjs --enable-source-maps " + Vite, true)]
    [InlineData("node", "--env-file-if-exists dev.env " + Vite, true)]
    [InlineData("node", "--env-file", false)]
    [InlineData("node", "--env-file " + Vite, false)]
    [InlineData("node", "--env-file= " + Vite, false)]
    [InlineData("node", "-r " + Vite + " app.mjs", false)]
    [InlineData("node", "-e " + Vite, false)]
    [InlineData("node", "--eval=foo " + Vite, false)]
    [InlineData("node", "app.mjs " + Vite, false)]
    [InlineData("node", "--unknown " + Vite, false)]
    [InlineData("node", "../" + Vite, false)]
    [InlineData("node.cmd", Vite, false)]
    [InlineData("other", Vite, false)]
    public void OnlyTheActualNodeScriptTriggersRestore(string file, string command, bool expected) =>
        Assert.Equal(expected, ViteLaunch.Matches(new(file, command.Split(' '))));

    [Theory]
    [InlineData("--env-file=stage.env " + Vite + " --base=/app/demo/stage/", true, true)]
    [InlineData("--env-file stage.env " + Vite + " --base /app/demo/stage/", true, true)]
    [InlineData("--env-file=stage.env " + Vite + " --base=/app/demo/stage/", false, false)]
    [InlineData("--env-file=/tmp/dev.env " + Vite + " --base=/app/demo/stage/", true, false)]
    [InlineData("--env-file C:\\env " + Vite + " --base=/app/demo/stage/", true, false)]
    [InlineData("--env-file=stage.env " + Vite + " --base /etc", true, false)]
    [InlineData("--env-file=stage.env app.mjs " + Vite + " --base /app/demo/stage/", true, false)]
    [InlineData("--require " + Vite + " app.mjs --base=/app/demo/stage/", true, false)]
    public void StageStillRequiresDeclaredBrowserUrl(string arguments, bool browser, bool valid)
    {
        using var f = new Fixture();
        var service = new LocalService("ui", new("node", arguments.Split(' ')), "http://127.0.0.1:6100/app/demo/stage/")
            { BrowserEntryPoint = browser };
        void Validate() => DeploymentValidator.ValidateStageCommands(new() { Services = [service] }, f.Store.ProjectPath("proj1"));
        if (valid) Validate();
        else Assert.Throws<InvalidDataException>(Validate);
    }

    private static LocalDeployment Plan(string name, bool joined = true) => new()
    {
        Services = [new(name, new("node", joined
            ? ["--env-file=" + Env, Vite, "--port", "5273"]
            : ["--env-file", Env, "./" + Vite, "--port", "5273"], "src/frontend"), "http://127.0.0.1:5273/", 10)]
    };

    [Theory]
    [InlineData("ui", true, "package-lock.json")]
    [InlineData("web", false, "npm-shrinkwrap.json")]
    [InlineData("frontend", true, "package-lock.json")]
    public async Task RestoredPreviewInstallsOnceBeforeStartingNode(string name, bool joined, string lockfile)
    {
        using var f = new Fixture();
        var root = Path.Combine(f.Store.ProjectPath("proj1"), "candidate");
        var dir = Path.Combine(root, "src/frontend");
        FactoryStore.AtomicWrite(Path.Combine(root, "scripts/dev.env"), "TEST_PREVIEW_FLAG=ready\n");
        FactoryStore.AtomicWrite(Path.Combine(dir, "package.json"), "{}");
        FactoryStore.AtomicWrite(Path.Combine(dir, lockfile), "{}");
        f.Commands.OnRun = (command, workspace) =>
        {
            Assert.Equal(root, workspace);
            Assert.Equal("npm", command.FileName);
            Assert.Equal("src/frontend", command.WorkingDirectory);
            Assert.Equal(new[] { "ci", "--include=dev", "--ignore-scripts", "--no-audit", "--no-fund" }, command.Arguments);
            FactoryStore.AtomicWrite(Path.Combine(dir, Vite), """
                if (process.env.TEST_PREVIEW_FLAG !== 'ready') process.exit(1);
                require('http').createServer((req,res)=>res.end("ok"))
                    .listen(Number(process.argv[3]), '127.0.0.1');
                """);
            return new CommandResult(0, "");
        };
        var plan = Plan(name, joined);
        for (var i = 0; i < 2; i++)
        {
            await using var preview = await QaPreviewHost.StartAsync(f.Store, "proj1", root, plan, f.Commands, default);
            preview.EnsureAlive();
        }
        Assert.Single(f.Commands.Calls);
    }

    [Theory]
    [InlineData("package.json")]
    [InlineData("package-lock.json")]
    public async Task MissingManifestOrLockfileDoesNotInstall(string onlyFile)
    {
        using var f = new Fixture();
        var root = Path.Combine(f.Store.ProjectPath("proj1"), "candidate");
        FactoryStore.AtomicWrite(Path.Combine(root, "src/frontend", onlyFile), "{}");
        var error = await Assert.ThrowsAsync<IOException>(() =>
            QaPreviewHost.StartAsync(f.Store, "proj1", root, Plan("ui"), f.Commands, default));
        Assert.Contains("package.json and an npm lockfile", error.Message);
        Assert.Empty(f.Commands.Calls);
    }

    [Fact]
    public void RecheckIsRestrictedToTheMissingViteEntryFromTheSavedPreview()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Deployment.Plan = Plan("ui");
        f.Store.Save(state);
        var task = f.Plan.Tasks[0];
        task.FailureKind = FailureKind.Infrastructure;
        task.Execution.DeveloperSummary = "Implemented";
        task.ReworkWorkspace = "attempt-03";
        var root = Path.Combine(f.Store.WorkspacePath("proj1", task.Id), task.ReworkWorkspace);
        var dir = Path.Combine(root, "src", "frontend");
        var entry = Path.GetFullPath(Path.Combine(dir, Vite));
        FactoryStore.AtomicWrite(Path.Combine(dir, "package.json"), "{}");
        FactoryStore.AtomicWrite(root + ".baseline.json", "{}");
        var error = $"QA preview service failed. Service: ui; PID: 123; exited with code 1. Error: Cannot find module '{entry}' MODULE_NOT_FOUND";
        bool Retry() => QaPreviewPolicy.CanRecheck(f.Store, "proj1", task);
        task.Error = error;
        Assert.False(Retry());
        FactoryStore.AtomicWrite(Path.Combine(dir, "package-lock.json"), "{}");
        Assert.True(Retry());
        task.Error = error.Replace("vite.js", "missing.js");
        Assert.False(Retry());
        task.Error = error.Replace("attempt-03", "attempt-02");
        Assert.False(Retry());
        task.Error = error.Replace("Service: ui;", "Service: api;");
        Assert.False(Retry());
        task.Error = error;
        task.FailureKind = FailureKind.Quality;
        Assert.False(Retry());
        task.FailureKind = FailureKind.Infrastructure;
        FactoryStore.AtomicWrite(entry, "");
        Assert.False(Retry());
    }
}
