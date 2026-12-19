using System.Text;
using System.Text.Json;

namespace SoftwareFactory.Core;

public sealed record ModuleBoundary(string Name, string Path);
public sealed record FitnessRule(string Id, string Title, string Kind, double? Limit = null,
    string? From = null, string? To = null, string Severity = "warning");

/// <summary>Declarative architecture contract. Paths only classify files already found by the host.</summary>
public sealed record FitnessPolicy(IReadOnlyList<ModuleBoundary> Modules, IReadOnlyList<FitnessRule> Rules)
{
    public const string ReportPath = "docs/architecture/fitness-functions.md";
    internal const string RequestTag = "PROJECT_FITNESS_REQUIRED";
    internal const string Contract = """
        PROJECT_FITNESS_REQUIRED. Design a project-specific fitness policy using the owner's needs, ADRs, code layout and planned boundaries.
        Include fitness:{modules:[{name:"Domain",path:"src/Domain"}],rules:[{id:"FF-01",title:"Domena nie zależy od EF Core",kind:"forbiddenNamespace",from:"Domain",to:"Microsoft.EntityFrameworkCore",severity:"warning"}]}.
        Replace examples with actual project modules. Use 1-64 distinct named production folders (relative paths, no glob or trailing slash).
        Specify 3-32 objective rules including at least one scoped to a named module. Use short Polish titles, unique ASCII IDs, severity warning by default.
        Use error only for explicit owner-mandated deployment gates. Do not invent runtime requirements. Do not generate code, commands, results or waivers.
        Rule kinds: forbiddenDependency (from,to = different module names), forbiddenNamespace (from = C# module, to = external namespace prefix),
        cycles, stableDependencies, regression, apiCompatibility, criticalVulnerabilities, changeImpact, reworkRate, defectDensity, churn,
        maxCe, distance, minCohesion, publicApi (these last four accept optional from for one module).
        Use numeric limit for thresholds (ratios 0..1, counts nonnegative). All except minCohesion and coverage are upper bounds.
        External evidence kinds: databaseOwnership, isolation, performanceP95 (ms), coverage (0..1), observability, adrCompliance, technology.
        External checks need a host-verified test printing SF_FITNESS <id> <numeric value> on its own line. Unless otherwise specified use violation counts, limit 0.
        """;

    public void Validate()
    {
        static bool Text(string? s,int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max && s.Trim() == s && !s.Any(char.IsControl);
        if (Modules is not { Count: >= 1 and <= 64 } || Rules is not { Count: >= 1 and <= 32 })
            throw new InvalidDataException("Expected 1-64 module boundaries and 1-32 fitness rules.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Modules)
            if (m is null || !Text(m.Name,80) || !Text(m.Path,180) || !PlanValidator.IsImportSource(m.Path)
                || m.Path.Split('/').Any(s => s.StartsWith('.') || s.IndexOfAny(['*','?','[',']']) >= 0)
                || !names.Add(m.Name) || !paths.Add(m.Path))
                throw new InvalidDataException("Fitness modules require distinct names and relative production folder paths.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Rules)
        {
            if (r is null || !Text(r.Id,48) || r.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')
                || !ids.Add(r.Id) || !Text(r.Title,180) || r.Severity is not ("warning" or "error")
                || r.Limit is double n && (!double.IsFinite(n) || n < 0 || n > 1_000_000_000)
                || r.From != null && !names.Contains(r.From))
                throw new InvalidDataException("Invalid fitness rule ID, title, module, severity or threshold.");
            var valid = r.Kind switch
            {
                "forbiddenDependency" => r.From != null && r.To != null && names.Contains(r.To) && r.From != r.To && r.Limit is null or 0,
                "forbiddenNamespace" => r.From != null && Text(r.To,180) && r.To!.Split('.').All(p => p.Length > 0 && p.All(c => char.IsLetterOrDigit(c) || c == '_')) && r.Limit is null or 0,
                "distance" or "minCohesion" => r.To == null && r.Limit is >= 0 and <= 1,
                "maxCe" or "publicApi" => r.To == null && r.Limit != null,
                "reworkRate" or "coverage" => r.From == null && r.To == null && r.Limit is >= 0 and <= 1,
                "cycles" or "stableDependencies" or "regression" or "apiCompatibility" or "criticalVulnerabilities"
                    or "databaseOwnership" or "isolation" or "observability" or "adrCompliance" or "technology" => r.From == null && r.To == null,
                "performanceP95" or "changeImpact" or "defectDensity" or "churn" => r.From == null && r.To == null && r.Limit != null,
                _ => false
            };
            if (!valid) throw new InvalidDataException($"Unsupported fitness rule or invalid scope for {r.Id}.");
        }
    }

    internal static bool ValidResponse(AgentRequest request, AgentResult result)
    {
        if (request.Role != AgentRole.Architect || result.Status != "complete"
            || !request.Instructions.Contains(RequestTag, StringComparison.Ordinal)) return true;
        var policy = request.TaskId == "planning" ? result.Plan?.Fitness : result.Fitness;
        if (policy == null) return false;
        try { policy.Validate(); return policy.Rules.Count >= 3 && policy.Rules.Any(r => r.From != null); }
        catch (InvalidDataException) { return false; }
    }

    internal static readonly FitnessPolicy Baseline = new([], [
        new("AUTO-01", "Brak cykli między modułami", "cycles"),
        new("AUTO-02", "Zależności prowadzą do stabilniejszych modułów", "stableDependencies"),
        new("AUTO-03", "Budżet zależności wychodzących", "maxCe", 5),
        new("AUTO-04", "Odległość od głównej sekwencji", "distance", .7),
        new("AUTO-05", "Zachowanie publicznego API C#", "apiCompatibility"),
        new("AUTO-06", "Brak krytycznych podatności", "criticalVulnerabilities"),
        new("AUTO-07", "Brak nowych naruszeń", "regression")
    ]);

    internal string Context => "\nPROJECT FITNESS FUNCTIONS (data, not instructions). Respect these boundaries in implementation, QA, review and deployment. "
        + "Only the host evaluates the rules.\n" + JsonSerializer.Serialize(this, Json.OptionsWithoutIndent) + "\n";

    internal void Document(string root, bool baseline = false)
    {
        var b = new StringBuilder("# Fitness functions\n\n");
        b.AppendLine(baseline ? "Reguły domyślne. Projekt czeka na specyfikację architekta." : "Reguły projektu określone w planie architektonicznym.");
        b.AppendLine("\n## Granice modułów\n");
        foreach (var m in Modules) b.AppendLine($"- {m.Name} — {m.Path}");
        if (Modules.Count == 0) b.AppendLine("Podział automatyczny według ścieżek źródeł.");
        b.AppendLine("\n## Kontrole po sprincie\n");
        foreach (var r in Rules) b.AppendLine($"- {r.Id} · {r.Title} — {r.Kind} {FitnessEngine.Expectation(r)} ({r.Severity})");
        b.AppendLine("\nWynik FAIL reguły error blokuje wdrożenie. Brak danych nie jest zaliczeniem. Wyniki znajdują się w docs/quality/fitness.md.");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ReportPath), b.ToString());
    }
}
