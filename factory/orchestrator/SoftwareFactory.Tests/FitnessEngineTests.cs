using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class FitnessEngineTests
{
    private static readonly ModuleBoundary[] Modules = [new("Domain", "src/Domain"), new("Data", "src/Data")];

    private static (string Root, ProjectState State) Project(Fixture f, IReadOnlyList<FitnessRule> rules)
    {
        var state = f.Store.Load("proj1");
        state.Plan = new() { Fitness = new(Modules, rules) };
        return (f.Store.ProjectPath("proj1"), state);
    }

    private static CodeQualityReport Sample(int run, bool cross = false)
    {
        var report = new CodeQualityReport { At = DateTimeOffset.UnixEpoch.AddDays(run), CSharpStatus = "complete" };
        var order = new ModuleType("src/App.csproj", "Order");
        var item = new ModuleType("src/App.csproj", "IItem");
        var storage = new ModuleType("src/App.csproj", "Storage");
        report.ModuleFacts.Declare(order, "src/Domain/Order.cs", false, true);
        report.ModuleFacts.Declare(item, "src/Domain/IItem.cs", true, true);
        report.ModuleFacts.Declare(storage, "src/Data/Storage.cs", false, false);
        report.ModuleFacts.Reference(order, item, "src/Domain/Order.cs", 5);
        if (cross) report.ModuleFacts.Reference(order, storage, "src/Domain/Order.cs", 8);
        return report;
    }

    [Fact]
    public void ThresholdsAreInclusiveAndOnlyFailingErrorRulesEnterDeploymentGate()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [
            new("OUT", "Outgoing", "maxCe", 0, "Domain"),
            new("COH", "Cohesion", "minCohesion", .5, "Domain"),
            new("D", "Distance", "distance", .5, "Domain"),
            new("API", "Public types", "publicApi", 2, "Domain"),
            new("LAYER", "Layer dependency", "forbiddenDependency", From: "Domain", To: "Data", Severity: "error"),
            new("NS", "Framework dependency", "forbiddenNamespace", From: "Domain", To: "System.Data")
        ]);
        var report = Sample(1, cross: true);
        report.ModuleFacts.UseNamespace("src/Domain/Order.cs", "System.Database", 4);
        report.ModuleFacts.UseNamespace("src/Domain/Order.cs", "System.Data.Common", 6);

        var snapshot = FitnessEngine.Publish(root, state, report, [], default);

        Assert.Equal("architect", snapshot.Source);
        Assert.Equal(["WARNING", "PASS", "PASS", "PASS", "FAIL", "WARNING"], snapshot.Checks.Select(c => c.Status));
        Assert.Equal("0.5", snapshot.Checks.Single(c => c.Id == "COH").Actual);
        Assert.Contains("src/Domain/Order.cs:8", snapshot.Checks.Single(c => c.Id == "LAYER").Evidence);
        var ns = snapshot.Checks.Single(c => c.Id == "NS");
        Assert.Equal("1", ns.Actual);
        Assert.Contains("System.Data.Common", ns.Evidence);
        Assert.Equal(50, snapshot.Score);
        Assert.Equal(3, snapshot.Violations);
        Assert.Contains("LAYER", Assert.Single(report.GateErrors));
        Assert.Contains("Layer dependency", File.ReadAllText(FactoryStore.SafePath(root, FitnessPolicy.ReportPath)));
        Assert.Contains("src/Domain/Order.cs:8", File.ReadAllText(FactoryStore.SafePath(root, FitnessEngine.ReportPath)));
        Assert.Equal(snapshot.Checks, FitnessEngine.Read(root, state)!.Checks);
    }

    [Fact]
    public void UnavailableGraphMeasuresAndMissingModulesAreNotPassesOrFailures()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [
            new("COH", "Isolated module", "minCohesion", .5),
            new("D", "No C# types", "distance", .5),
            new("API", "No C# API", "publicApi", 2),
            new("NS", "No Roslyn evidence", "forbiddenNamespace", From: "Domain", To: "System.Data"),
            new("MISSING", "Missing module", "maxCe", 1, "Data", Severity: "error"),
            new("LAYER", "Missing target", "forbiddenDependency", From: "Domain", To: "Data"),
            new("NEW", "New failures", "regression")
        ]);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, "src/Domain/index.ts"), "export const total = 10;");
        var report = new CodeQualityReport();
        var result = FitnessEngine.Publish(root, state, report, [], default);
        Assert.Equal("complete", result.Structure.Status);
        Assert.All(result.Checks, c => { Assert.Equal("NOT MEASURED", c.Status); Assert.Null(c.Actual); });
        Assert.Equal(0, Assert.Single(result.History).Measured);
        Assert.Null(result.Score);
        Assert.Null(result.Violations);
        Assert.Empty(report.GateErrors);
    }

    [Fact]
    public void CriticalVulnerabilityGateRequiresCompleteSeverityEvidenceFromBothScans()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [new("SNYK", "Critical", "criticalVulnerabilities", Severity: "error")]);
        var missing = Sample(1);
        missing.Snyk = new("clean", 0, "");
        var incomplete = Sample(2);
        incomplete.Snyk = new("clean", 0, "");
        incomplete.SnykCode = new("findings", 1, "", 2, [new("one", "critical", "Example")]);
        var unspecified = Sample(3);
        unspecified.Snyk = new("findings", 1, "", 1) { SeverityTotals = new(0, 0, 0, 0, 1) };
        unspecified.SnykCode = new("clean", 0, "");
        foreach (var scan in new[] { missing, incomplete, unspecified })
        {
            var result = FitnessEngine.Publish(root, state, scan, [], default);
            Assert.Equal("NOT MEASURED", Assert.Single(result.Checks).Status);
            Assert.Null(result.Score);
            Assert.Empty(scan.GateErrors);
        }

        var critical = Sample(4);
        critical.Snyk = new("findings", 1, "", 3) { SeverityTotals = new(2, 1, 0, 0) };
        critical.SnykCode = new("findings", 1, "", 1, [new("two", "Critical", "Example")]);
        var failed = Assert.Single(FitnessEngine.Publish(root, state, critical, [], default).Checks);
        Assert.Equal(("FAIL", "3"), (failed.Status, failed.Actual));
        Assert.Single(critical.GateErrors);
        var clean = Sample(5);
        clean.Snyk = new("clean", 0, "");
        clean.SnykCode = new("clean", 0, "");
        Assert.Equal("PASS", Assert.Single(FitnessEngine.Publish(root, state, clean, [], default).Checks).Status);
        Assert.Empty(clean.GateErrors);
    }

    [Fact]
    public void IncompleteGraphDoesNotEraseLastComparableRulesOrDependencies()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [
            new("LAYER", "Isolation", "forbiddenDependency", From: "Domain", To: "Data"),
            new("REG", "Regression", "regression", Severity: "error")
        ]);
        state.ActiveSprintId = "sprint-0001";
        var first = FitnessEngine.Publish(root, state, Sample(1), [], default);
        Assert.Null(first.NewViolations);
        Assert.Null(first.NewDependencies);
        Assert.Equal("PASS", first.Checks[0].Status);
        Assert.Equal("NOT MEASURED", first.Checks[1].Status);

        state.ActiveSprintId = "sprint-0002";
        var incomplete = Sample(2, true);
        incomplete.CSharpStatus = "partial";
        var partial = FitnessEngine.Publish(root, state, incomplete, [], default);
        Assert.Null(partial.Score);
        Assert.Null(partial.NewDependencies);
        var changed = Sample(3, true);
        var next = FitnessEngine.Publish(root, state, changed, [], default);
        Assert.Equal(2, next.History.Count);
        Assert.Equal(1, next.NewViolations);
        Assert.Equal(1, next.NewDependencies);
        Assert.Equal(0, next.RemovedDependencies);
        Assert.Contains("+ Domain → Data", next.DriftExamples);
        Assert.Equal("FAIL", next.Checks.Single(c => c.Id == "REG").Status);
        Assert.Contains("REG", Assert.Single(changed.GateErrors));

        state.ActiveSprintId = "sprint-0003";
        var repaired = FitnessEngine.Publish(root, state, Sample(4), [], default);
        Assert.Equal(1, repaired.RemovedDependencies);
        Assert.Equal(0, repaired.NewViolations);
        Assert.Equal(100, repaired.Score);
    }

    [Fact]
    public void PublicSignaturesStayHashedAndRemovalStaysVisibleUntilRestored()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [new("API", "Compatibility", "apiCompatibility", Severity: "error")]);
        const string signature = "Example.Contract.NewOrder(int)";
        string Publish(int run, bool present, bool partial = false)
        {
            var report = Sample(run);
            report.ModuleFacts.AddSymbol("Example.Contract");
            if (present) report.ModuleFacts.AddSymbol(signature);
            if (partial) report.CSharpStatus = "partial";
            return Assert.Single(FitnessEngine.Publish(root, state, report, [], default).Checks).Status;
        }
        Assert.Equal("NOT MEASURED", Publish(1, true));
        Assert.DoesNotContain(signature, File.ReadAllText(FactoryStore.SafePath(root, ".factory/history/fitness.json")));
        Assert.Equal("NOT MEASURED", Publish(2, false, true));
        Assert.Equal("FAIL", Publish(3, false));
        Assert.Equal("FAIL", Publish(4, false));
        Assert.Equal("PASS", Publish(5, true));
    }

    [Fact]
    public void HostEvidenceUsesWorstValidValueAndCannotCarryAcrossSourceVersionsOrNewSprints()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [
            new("LATENCY", "Latency", "performanceP95", 300),
            new("COVER", "Coverage", "coverage", .8),
            new("DB", "Ownership", "databaseOwnership")
        ]);
        VerificationRecord Record(string text, int exit = 0, string? location = null) =>
            new(new("verify", []), exit, text, location ?? root, DateTimeOffset.UtcNow);
        CodeQualityReport Version(int run, char hash = 'a') => new() { At = DateTimeOffset.UnixEpoch.AddDays(run), SourceFingerprint = new string(hash, 64) };
        var initial = FitnessEngine.Publish(root, state, Version(1), [
            Record("SF_FITNESS DB 0\nSF_FITNESS LATENCY 920", 1),
            Record("SF_FITNESS DB 0\nSF_FITNESS COVER 0.1", location: Path.Combine(root, "workspace")),
            Record("SF_FITNESS LATENCY 301\nSF_FITNESS COVER 0.8\nSF_FITNESS COVER 1.1"),
            Record("SF_FITNESS COVER 0.9\nSF_FITNESS LATENCY 5\nSF_FITNESS DB NaN\nSF_FITNESS DB -1\nSF_FITNESS DB 0 extra\nmarker-not-exported")
        ], default);
        Assert.Equal(["WARNING", "PASS", "NOT MEASURED"], initial.Checks.Select(c => c.Status));
        Assert.Equal("301", initial.Checks[0].Actual);
        Assert.Equal("0.8", initial.Checks[1].Actual);
        Assert.Equal(50, initial.Score);
        Assert.DoesNotContain("marker-not-exported", Json.Serialize(initial));
        Assert.Equal(50, FitnessEngine.Publish(root, state, Version(2), [], default).Score);
        Assert.Null(FitnessEngine.Publish(root, state, Version(3, 'b'), [], default).Score);
        state.ActiveSprintId = "sprint-0001";
        FitnessEngine.Publish(root, state, Version(4), [Record("SF_FITNESS DB 0")], default);
        state.ActiveSprintId = "sprint-0002";
        Assert.Null(FitnessEngine.Publish(root, state, Version(5), [], default).Score);
    }

    [Fact]
    public void PolicyChangeAndDamagedOrMismatchedSnapshotStartANewHistory()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [new("CE", "Budget", "maxCe", 2, "Domain")]);
        FitnessEngine.Publish(root, state, Sample(1, true), [], default);
        state.Plan!.Fitness = new(Modules, [new("CE", "Budget", "maxCe", 0, "Domain")]);
        var revised = FitnessEngine.Publish(root, state, Sample(2, true), [], default);
        Assert.Single(revised.History);
        Assert.Null(revised.NewViolations);
        Assert.Null(revised.NewDependencies);
        Assert.Equal("WARNING", Assert.Single(revised.Checks).Status);
        state.FitnessAt = DateTimeOffset.UnixEpoch;
        Assert.Null(FitnessEngine.Read(root, state));
        state.FitnessAt = revised.At;
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ".factory/history/fitness.json"), "{bad");
        Assert.Null(FitnessEngine.Read(root, state));
        var recovered = FitnessEngine.Publish(root, state, Sample(3, true), [], default);
        Assert.Single(recovered.History);
        Assert.Null(recovered.NewViolations);
        Assert.NotEmpty(recovered.Limitations);
    }

    [Fact]
    public void ArchitectMustReturnProjectRulesInTheRequestedPlanningStage()
    {
        var planning = new AgentRequest(AgentRole.Architect, "planning", ".", FitnessPolicy.Contract, "");
        var sprint = planning with { TaskId = "sprint-planning" };
        var global = new FitnessPolicy(Modules, [
            new("CYC", "Cycles", "cycles"), new("REG", "Regression", "regression"), new("CE", "Budget", "maxCe", 1)
        ]);
        var scoped = global with { Rules = [.. global.Rules, new("DEP", "Isolation", "forbiddenDependency", From: "Domain", To: "Data")] };
        Assert.False(FitnessPolicy.ValidResponse(planning, new() { Fitness = scoped }));
        Assert.False(FitnessPolicy.ValidResponse(planning, new() { Plan = new() { Fitness = global } }));
        Assert.False(FitnessPolicy.ValidResponse(sprint, new() { Plan = new() { Fitness = scoped } }));
        Assert.False(FitnessPolicy.ValidResponse(sprint, new() { Fitness = scoped with { Rules = [scoped.Rules[^1]] } }));
        Assert.True(FitnessPolicy.ValidResponse(planning, new() { Plan = new() { Fitness = scoped } }));
        Assert.True(FitnessPolicy.ValidResponse(sprint, new() { Fitness = scoped }));
        Assert.True(FitnessPolicy.ValidResponse(planning, new() { Status = "needsInput" }));
        Assert.True(FitnessPolicy.ValidResponse(sprint with { Instructions = "No policy requested" }, new()));
    }

    [Fact]
    public void MalformedBoundariesAndUnsupportedRulesAreRejectedBeforeAnyPublication()
    {
        using var f = new Fixture();
        var (root, state) = Project(f, [new("BASE", "Budget", "maxCe", 2, "Domain")]);
        var valid = state.Plan!.Fitness!;
        var rule = valid.Rules[0];
        FitnessPolicy[] invalid = [
            valid with { Modules = [new("Domain", "../outside")] },
            valid with { Modules = [new("Domain", "src/*")] },
            valid with { Modules = [new("Domain", "src/Domain"), new("Alias", "src/DOMAIN")] },
            valid with { Rules = [rule, rule with { Id = "base" }] },
            valid with { Rules = [rule with { Kind = "script" }] },
            valid with { Rules = [rule with { From = "Missing" }] },
            valid with { Rules = [rule with { Limit = double.NaN }] },
            valid with { Rules = [rule with { Severity = "skip" }] },
            valid with { Rules = [new("LAYER", "Bad target", "forbiddenDependency", From: "Domain", To: "Domain")] },
            valid with { Rules = [new("NS", "Bad namespace", "forbiddenNamespace", From: "Domain", To: "A..B")] },
            valid with { Rules = [new("RATIO", "Invalid coverage", "coverage", 1.1)] }
        ];
        foreach (var policy in invalid)
        {
            state.Plan.Fitness = policy;
            Assert.Throws<InvalidDataException>(() => FitnessEngine.Publish(root, state, Sample(1), [], default));
        }
        Assert.Null(state.FitnessAt);
        Assert.False(File.Exists(FactoryStore.SafePath(root, FitnessEngine.ReportPath)));
        Assert.False(File.Exists(FactoryStore.SafePath(root, FitnessPolicy.ReportPath)));
    }
}
