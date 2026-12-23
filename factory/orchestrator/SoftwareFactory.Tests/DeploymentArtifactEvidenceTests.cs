using System.Security.Cryptography;
using System.Text;
using SoftwareFactory.Core;
using Xunit;
using Evidence = SoftwareFactory.Core.FactoryOrchestrator.DeploymentArtifactEvidence;

namespace SoftwareFactory.Tests;

public sealed class DeploymentArtifactEvidenceTests
{
    private const string Legacy = "tests/browser/.e2e-data/orders.db";

    [Fact]
    public void AcceptedCheckoutKeepsExistingBrowserDataOutsideActualStageInput()
    {
        using var f = new Fixture();
        var source = f.Store.ProjectPath("proj1");
        Write(source, "src/app.cs", "source");
        Write(source, Legacy, "private data");
        Write(source, Legacy + "-wal", "old transactions");
        var evidence = Evidence.Begin(f.Store, "proj1", source);
        var target = Path.Combine(f.Store.Root, "snapshot");
        evidence.RecordStage(StageReleaseSnapshots.CopySource(source, target));
        var report = evidence.Complete();
        Assert.True(report.Passed);
        Assert.Equal(3, Assert.Single(report.Inventories).Before.Entries);
        Assert.False(File.Exists(Path.Combine(target, Legacy)));
        Assert.True(File.Exists(Path.Combine(target, "src/app.cs")));
        Assert.Equal("private data", File.ReadAllText(Path.Combine(source, Legacy)));
    }

    [Fact]
    public void RecordsBothCheckoutsAndExactStageInputsOutsideTheCandidate()
    {
        using var f = new Fixture();
        var accepted = f.Store.ProjectPath("proj1");
        var candidate = Path.Combine(f.Store.Root, "candidate");
        var snapshot = Path.Combine(f.Store.Root, "snapshot");
        Write(accepted, Legacy, "private data");
        Write(accepted, ".factory/history/.e2e-data/bad.db", "host");
        Write(accepted, "src/node_modules/.e2e-data/ignored.db", "dependency");
        Write(candidate, "src/application.db", "normal project database");
        Write(candidate, "tests/fixtures/example.sqlite", "fixture");
        var evidence = Evidence.Begin(f.Store, "proj1", candidate);
        var sourceHashes = StageReleaseSnapshots.CopySource(candidate, snapshot);
        evidence.RecordStage(sourceHashes);
        Directory.Delete(snapshot, true);
        var report = evidence.Complete();
        Assert.True(report.Passed);
        Assert.Equal(0, report.ForbiddenStageEntries);
        Assert.Equal(2, report.Inventories.Length);
        var baseline = Assert.Single(report.Inventories, c => c.Checkout == "accepted");
        Assert.Equal(baseline.Before.Sha256, baseline.After.Sha256);
        var folder = Path.Combine(f.Store.HistoryPath("proj1"), "deployment-artifacts", report.RunId);
        var before = File.ReadAllText(Path.Combine(folder, baseline.Before.File));
        Assert.Equal(baseline.Before.Sha256, Hash(before));
        var files = Json.Parse<Dictionary<string, string?>>(before);
        Assert.Equal(Hash("private data"), files[Legacy]);
        Assert.Equal(2, files.Count); // Directory marker plus the database.
        Assert.DoesNotContain("private data", before);
        Assert.DoesNotContain(f.Store.Root, Json.Serialize(report));
        var stage = File.ReadAllText(Path.Combine(folder, report.StageSource.File));
        Assert.Equal(report.StageSource.Sha256, Hash(stage));
        Assert.Equal(sourceHashes.Count, report.StageSource.Entries);
        var recorded = Json.Parse<Dictionary<string, string>>(stage);
        foreach (var (path, hash) in sourceHashes) Assert.Equal(hash, recorded[path]);
        Assert.False(Directory.Exists(Path.Combine(candidate, ".factory")));
    }

    [Theory]
    [InlineData(true, "changed", Legacy)]
    [InlineData(true, "removed", Legacy)]
    [InlineData(false, "added", "tests/browser/.e2e-data/tickets/1.pdf")]
    [InlineData(false, "added", "local/test.sqlite3")]
    [InlineData(false, "added", "cache/example.db-wal")]
    [InlineData(false, "added", "cache/example.db-shm")]
    [InlineData(false, "added", "cache/example.sqlite-journal")]
    public void FailsOnMutationsEvenAfterCapturingACleanSnapshot(bool accepted, string mutation, string path)
    {
        using var f = new Fixture();
        var candidate = Path.Combine(f.Store.Root, "candidate");
        var target = accepted ? f.Store.ProjectPath("proj1") : candidate;
        Write(candidate, "src/program.cs", "example");
        if (mutation != "added") Write(target, path, "before");
        var evidence = Evidence.Begin(f.Store, "proj1", candidate);
        evidence.RecordStage(StageReleaseSnapshots.CopySource(candidate, Path.Combine(f.Store.Root, "snapshot")));
        if (mutation == "removed") File.Delete(Path.Combine(target, path));
        else Write(target, path, "after");
        var error = Record.Exception(() => evidence.Complete());
        Assert.NotNull(error);
        Assert.Equal("RevisionRequiredException", error.GetType().Name);
        // Creating a new .e2e-data directory adds both its directory marker and the file.
        var count = mutation == "added" && path.Contains(".e2e-data/") ? 2 : 1;
        Assert.Contains($"\"{mutation}\": {count}", error.Message);
        Assert.False(ReadReport(f).Passed);
    }

    [Theory]
    [InlineData("tests/browser/.e2e-data/file.pdf")]
    [InlineData("tests/browser/test.db")]
    [InlineData("orders.sqlite3-wal")]
    public void RejectsForbiddenStageInputsEvenIfOriginalFilesAreUnchanged(string path)
    {
        using var f = new Fixture();
        var accepted = f.Store.ProjectPath("proj1");
        Write(accepted, path, "already present");
        var evidence = Evidence.Begin(f.Store, "proj1", accepted);
        var error = Record.Exception(() => evidence.RecordStage(new() { [path] = Hash("already present") }));
        Assert.NotNull(error);
        Assert.Equal("RevisionRequiredException", error.GetType().Name);
        var report = ReadReport(f);
        Assert.False(report.Passed);
        Assert.Equal(1, report.ForbiddenStageEntries);
        Assert.Single(report.Inventories);
        Assert.Equal("already present", File.ReadAllText(Path.Combine(accepted, path)));
    }

    [Fact]
    public void RequiresActualStageManifestAndNeverFollowsDirectoryLinks()
    {
        using var f = new Fixture();
        var root = f.Store.ProjectPath("proj1");
        var external = Path.Combine(f.Store.Root, "outside");
        Write(external, Legacy, "private");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(root, "link"), external);
        var evidence = Evidence.Begin(f.Store, "proj1", root);
        Assert.Throws<InvalidOperationException>(() => evidence.Complete());
        evidence.RecordStage(new() { ["src/program.cs"] = Hash("example") });
        Assert.Equal(0, Assert.Single(evidence.Complete().Inventories).Before.Entries);
    }

    private static Evidence.Report ReadReport(Fixture f) =>
        Json.Parse<Evidence.Report>(File.ReadAllText(Assert.Single(Directory.GetFiles(
            Path.Combine(f.Store.HistoryPath("proj1"), "deployment-artifacts"), "report.json", SearchOption.AllDirectories))));

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void Write(string root, string path, string value) =>
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, path), value);
}
