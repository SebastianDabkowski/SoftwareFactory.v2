using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class ModuleAnalysisTests
{
    [Fact]
    public async Task RoslynIncludesInterfacesAbstractTypesAndNamespaceEvidenceWithoutChangingTheClassGraph()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        Write("src/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write("src/Domain/Types.cs", """
            namespace Domain;
            public interface IOrder { string Key { get; } }
            public abstract class Base { public System.Text.StringBuilder Text { get; set; } }
            internal class Container { public class Hidden {} }
            """);
        Write("src/Checkout/Service.cs", """
            public partial class Checkout : Domain.Base
            {
                public Domain.IOrder Order { get; set; }
            }
            """);
        Write("src/Checkout/Service.Api.cs", """
            public partial class Checkout
            {
                public void Store(Domain.IOrder order) {}
                private void PrivateImplementation() {}
            }
            """);
        Write("src/Tests/Watcher.cs", "public class Watcher { public Checkout Subject { get; set; } }");
        var restore = await new ProcessCommandRunner().RunAsync(new("dotnet", ["restore", "src/App.csproj"], TimeoutSeconds: 60), root, default);
        Assert.True(restore.ExitCode == 0, restore.Output);
        var report = new CodeQualityReport();
        await RoslynCodeQuality.AnalyzeAsync(root, report, new(), default);
        Assert.Equal(0, report.CompilerErrors);
        ModuleBoundary[] boundaries = [new("Domain", "src/Domain"), new("Checkout", "src/Checkout")];
        var analysis = ModuleAnalyzer.Measure(report, EmptyWeb(), boundaries);
        Assert.Equal("complete", analysis.Status);
        Assert.Equal(2, analysis.Modules.Count);
        var domain = analysis.Modules.Single(m => m.Name == "Domain");
        Assert.Equal((4, 1, 0), (domain.Size, domain.Ca, domain.Ce));
        Assert.Equal(2, domain.PublicApi);
        Assert.Equal(.5, domain.Abstractness);
        Assert.Equal(.5, domain.Distance);
        Assert.Equal(0d, domain.Instability);
        var service = analysis.Modules.Single(m => m.Name == "Checkout");
        Assert.Equal((1, 0, 1), (service.Size, service.Ca, service.Ce));
        Assert.Equal(1d, service.Instability);
        Assert.Equal(0d, service.Distance);
        Assert.Equal(2, Assert.Single(analysis.Links).Count);
        Assert.Contains(ModuleAnalyzer.ExternalUses(report, boundaries),
            use => use.Module == "Domain" && use.Namespace == "System.Text" && use.File == "src/Domain/Types.cs" && use.Line == 3);
        var symbols = ModuleAnalyzer.PublicSymbols(report).ToArray();
        Assert.Contains(symbols, name => name.Contains("Checkout.Store(", StringComparison.Ordinal));
        Assert.Contains(symbols, name => name.Contains("Domain.IOrder.Key", StringComparison.Ordinal));
        Assert.DoesNotContain(symbols, name => name.Contains("PrivateImplementation") || name.Contains("Hidden") || name.Contains("Watcher"));
        Assert.DoesNotContain(report.Classes, c => c.Name.EndsWith(".IOrder", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Dependencies, edge => edge.To.EndsWith(".IOrder", StringComparison.Ordinal));
        Assert.Contains(report.Dependencies, edge => edge.From == "global::Watcher" && edge.To == "global::Checkout");
        Assert.DoesNotContain("moduleFacts", Json.Serialize(report));

        void Write(string file, string content) => FactoryStore.AtomicWrite(FactoryStore.SafePath(root, file), content);
    }

    [Fact]
    public void DirectedLinksAreDistinctFromReferencesAndCyclesAreCollapsedForDepth()
    {
        var web = new ArchitectureGraph("web");
        ModuleBoundary[] boundaries = [new("A", "src/A"), new("B", "src/B"), new("C", "src/C"), new("D", "src/D"), new("E", "src/E")];
        foreach (var file in new[] { "src/A/x.ts", "src/A/y.ts", "src/B/b.ts", "src/C/c.ts", "src/D/d.ts", "src/E/e.ts", "src/D/app.test.tsx" })
            web.Nodes.Add(file, new(file, file, 1));
        web.Edges.UnionWith([
            ("src/A/x.ts", "src/A/y.ts"), ("src/A/x.ts", "src/B/b.ts"), ("src/A/y.ts", "src/B/b.ts"),
            ("src/B/b.ts", "src/C/c.ts"), ("src/C/c.ts", "src/B/b.ts"),
            ("src/D/d.ts", "src/A/x.ts"), ("src/E/e.ts", "src/A/y.ts"), ("src/D/app.test.tsx", "src/C/c.ts")
        ]);
        var result = ModuleAnalyzer.Measure(new(), web, boundaries);
        Assert.Equal("complete", result.Status);
        var a = result.Modules.Single(m => m.Name == "A");
        Assert.Equal((2, 1, 1, 2), (a.Ca, a.Ce, a.InternalEdges, a.ExternalEdges));
        Assert.Equal(1d / 3, a.Cohesion);
        Assert.Equal(1d / 3, a.Instability);
        Assert.Null(a.Abstractness);
        Assert.Null(a.Distance);
        Assert.Null(a.PublicApi);
        Assert.Null(a.Cycle);
        Assert.Equal(5, result.Links.Count);
        Assert.Equal(2, result.Links.Single(l => l.From == "A" && l.To == "B").Count);
        Assert.Equal(1, result.StableViolations);
        Assert.Equal("B", Assert.Single(result.Links, link => link.StableViolation).From);
        Assert.Equal((1, 2), (result.CyclicGroups, result.CyclicModules));
        Assert.Equal(["B", "C"], result.Modules.Where(m => m.Cycle == 1).Select(m => m.Name));
        Assert.Equal(.25, result.Density);
        Assert.Equal(.5, result.PropagationCost);
        Assert.Equal(2, result.Depth);
    }

    [Fact]
    public void LongestDirectoryPrefixWinsAndTestSourcesDoNotJoinProduction()
    {
        ModuleBoundary[] modules = [new("Domain", "src/Domain"), new("Auth", "src/Domain/Auth")];
        Assert.Equal("Auth", ModuleAnalyzer.Resolve("src/Domain/Auth/Types/Login.cs", modules));
        Assert.Equal("Domain", ModuleAnalyzer.Resolve("src/Domain/Authenticator/Login.cs", modules));
        Assert.Equal("src/Domain2", ModuleAnalyzer.Resolve("src/Domain2/Other.cs", modules));
        Assert.Equal("src/backend/App.Api/Features/Auth", ModuleAnalyzer.Resolve("src/backend/App.Api/Features/Auth/Types/Login.cs", modules));
        Assert.Equal("src/frontend/src/seller", ModuleAnalyzer.Resolve("src/frontend/src/seller/forms/Input.tsx", modules));
        Assert.Null(ModuleAnalyzer.Resolve("src/Domain/Auth/Login.spec.ts", modules));
        Assert.Null(ModuleAnalyzer.Resolve("src/Domain.Tests/Verification.cs", modules));
        Assert.Null(ModuleAnalyzer.Resolve("tests/Regression.cs", modules));
    }

    [Fact]
    public void IsolatedModulesAndMissingInputDoNotImplyInstabilityOrPerfectCohesion()
    {
        var empty = ModuleAnalyzer.Measure(new(), EmptyWeb(), []);
        Assert.Equal("notApplicable", empty.Status);
        Assert.Null(empty.Depth);
        var report = new CodeQualityReport { CSharpStatus = "complete" };
        report.ModuleFacts.Declare(new("src/Lib.csproj", "global::Data"), "src/Lib/Data.cs", false, false);
        var result = ModuleAnalyzer.Measure(report, EmptyWeb(), []);
        var metric = Assert.Single(result.Modules);
        Assert.Null(metric.Instability);
        Assert.Null(metric.Distance);
        Assert.Null(metric.Cohesion);
        Assert.Equal(0, metric.PublicApi);
        Assert.Equal(0d, metric.Abstractness);
        Assert.Null(result.Density);
        Assert.Null(result.PropagationCost);
        Assert.Equal(0, result.Depth);
        report.CSharpStatus = "partial";
        Assert.Equal("partial", ModuleAnalyzer.Measure(report, EmptyWeb(), []).Status);
    }

    [Fact]
    public void LargeGraphsAndUnresolvedImportsAreMarkedPartialAndCancellationPropagates()
    {
        var web = new ArchitectureGraph("web") { Unresolved = 1 };
        web.Nodes.Add("src/App.ts", new("App", "src/App.ts", 1));
        Assert.Equal("partial", ModuleAnalyzer.Measure(new(), web, []).Status);
        web.Unresolved = 0;
        for (var i = 0; i < 140; i++)
        {
            var file = $"src/Features/F{i}/App.tsx";
            web.Nodes.Add(file, new(file, file, 1));
        }
        var result = ModuleAnalyzer.Measure(new(), web, []);
        Assert.Equal("partial", result.Status);
        Assert.Equal(128, result.Modules.Count);
        Assert.NotEmpty(result.Limitations);
        Assert.Throws<OperationCanceledException>(() => ModuleAnalyzer.Measure(new(), web, [], new CancellationToken(true)));
    }

    private static ArchitectureGraph EmptyWeb() => new("web") { Status = "notApplicable" };
}
