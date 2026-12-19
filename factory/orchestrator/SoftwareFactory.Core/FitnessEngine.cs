using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoftwareFactory.Core;

public sealed record FitnessCheck(string Id, string Title, string Kind, string Severity, string Status, string Expectation,
    string? Actual, string? Evidence, string? Advice);
public sealed record FitnessPoint(DateTimeOffset At, string? SprintId, int? Score, int? Violations, int? NewViolations,
    int Passed, int Measured, int Total, int? CyclicGroups, int? StableViolations, long? Churn, double? ReworkRate, Dictionary<string,string> Outcomes);
public sealed record FitnessReport(DateTimeOffset At, string? SprintId, string Source, int? Score, int? Violations, int? NewViolations,
    ModuleAnalysis Structure, EvolutionAnalysis Evolution, IReadOnlyList<FitnessCheck> Checks, IReadOnlyList<FitnessPoint> History,
    IReadOnlyList<string> Limitations, int? NewDependencies, int? RemovedDependencies, IReadOnlyList<string> DriftExamples);

public static class FitnessEngine
{
    public const string ReportPath = "docs/quality/fitness.md";
    private const string SnapshotPath = ".factory/history/fitness.json";
    private const string Missing = "NOT MEASURED";
    private sealed record Snapshot(FitnessReport Report, string PolicyKey, string[]? Links, string[]? Symbols,
        Dictionary<string, bool> LastFailures, string Fingerprint, Dictionary<string, double> Evidence);
    private sealed record Measurement(double? Value, string? Evidence, string? Advice = null);
    private static string Format(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Minimum(FitnessRule r) => r.Kind is "minCohesion" or "coverage";
    internal static string Expectation(FitnessRule r)
    {
        var scope = r.From == null ? "" : r.From + (r.To == null ? "" : " → " + r.To) + " ";
        return scope + (Minimum(r) ? "≥ " : "≤ ") + Format(r.Limit ?? 0) + (r.Kind == "performanceP95" ? " ms" : "");
    }

    private static Snapshot? Previous(string root, ProjectState state)
    {
        if (state.FitnessAt == null) return null;
        try
        {
            using var stream = File.Open(FactoryStore.SafePath(root, SnapshotPath), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 6 * 1024 * 1024) return null;
            var data = JsonSerializer.Deserialize<Snapshot>(stream, Json.Options);
            if (data is not { Report: { Structure: { Modules: not null, Links: not null, Limitations: not null },
                    Evolution: { Files: not null, TemporalCoupling: not null, Limitations: not null }, History.Count: <= 30, Checks.Count: <= 32,
                    Limitations: not null, DriftExamples: not null }, LastFailures: not null, Evidence: not null }
                || data.Report.At != state.FitnessAt || data.Report.History.Any(p => p == null || p.Outcomes == null)
                || data.Report.Checks.Any(c => c == null) || data.Report.Structure.Modules.Any(m => m == null)
                || data.Report.Structure.Links.Any(l => l == null) || data.Report.Evolution.Files.Any(f => f == null)
                || data.Report.Evolution.TemporalCoupling.Any(p => p == null)) return null;
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        { return null; }
    }

    public static FitnessReport? Read(string root, ProjectState state) => Previous(root, state)?.Report;

    internal static FitnessReport Publish(string root, ProjectState state, CodeQualityReport report,
        IEnumerable<VerificationRecord> verified, CancellationToken ct, string? completedSprintId = null)
    {
        var sprintId = completedSprintId ?? state.ActiveSprintId;
        var custom = state.Plan?.Fitness;
        custom?.Validate();
        var policy = custom ?? FitnessPolicy.Baseline;
        var key = Hash(Json.Serialize(policy));
        var last = Previous(root, state);
        var notes = new List<string>();
        if (state.FitnessAt != null && last == null) notes.Add("Nie udało się odczytać poprzedniego pomiaru.");
        if (last != null && last.PolicyKey != key)
        {
            notes.Add("Zmieniły się zasady oceny. Rozpoczęto nową serię pomiarów.");
            last = null;
        }
        var structure = ModuleAnalyzer.Measure(report, report.WebGraph ?? WebModuleGraph.Read(root, ct), policy.Modules, ct);
        var evolution = ArchitectureEvolution.Measure(root, state, report, policy.Modules, ct);
        var complete = structure.Status == "complete";
        var links = complete ? structure.Links.Select(l => $"{l.From} → {l.To}").Order(StringComparer.Ordinal).ToArray() : null;
        var added = links != null && last?.Links != null ? links.Except(last.Links).ToArray() : null;
        var removed = links != null && last?.Links != null ? last.Links.Except(links).ToArray() : null;
        var drift = (added ?? []).Select(x => "+ " + x).Concat((removed ?? []).Select(x => "− " + x)).Take(10).ToArray();
        // Keep only hashes of public signatures. Pin the reference until a breaking change is fixed.
        var symbols = report.CSharpStatus == "complete" && report.CompilerErrors == 0 && !report.ModuleFacts.Truncated
            ? ModuleAnalyzer.PublicSymbols(report).Select(Hash).ToArray() : null;
        var external = ModuleAnalyzer.ExternalUses(report, policy.Modules).ToArray();
        var measurements = Evidence(root, verified, policy);
        if (sprintId == null && last != null && report.SourceFingerprint.Length != 0 && last.Fingerprint == report.SourceFingerprint)
            foreach (var (id,value) in last.Evidence) measurements.TryAdd(id,value);
        var checks = new List<FitnessCheck>();
        var failures = last?.LastFailures ?? new Dictionary<string,bool>();
        var newFailures = 0;
        var comparable = false;
        foreach (var rule in policy.Rules.Where(r => r.Kind != "regression"))
        {
            ct.ThrowIfCancellationRequested();
            var value = Measure(rule);
            var result = Result(rule,value);
            checks.Add(result);
            if (result.Status == Missing) continue;
            bool failed = result.Status != "PASS";
            if (failures.TryGetValue(rule.Id, out var previouslyFailed))
            {
                comparable = true;
                if (failed && !previouslyFailed) newFailures++;
            }
            failures[rule.Id] = failed;
        }
        int? regressions = comparable ? newFailures : null;
        foreach (var rule in policy.Rules.Where(r => r.Kind == "regression"))
            checks.Add(Result(rule,new(regressions, comparable ? "Porównanie z ostatnim dostępnym wynikiem każdej reguły." : "Brak porównywalnego pomiaru.",
                "Sprawdź reguły, które wcześniej były spełnione.")));
        var passed = checks.Count(c => c.Status == "PASS");
        var measured = checks.Count(c => c.Status != Missing);
        int? score = measured == 0 ? null : (int)Math.Round(100d * passed / measured, MidpointRounding.AwayFromZero);
        int? violations = measured == 0 ? null : measured - passed;
        var point = new FitnessPoint(report.At, sprintId, score, violations, regressions, passed, measured, checks.Count,
            complete ? structure.CyclicGroups : null, complete ? structure.StableViolations : null, evolution.Added + evolution.Deleted,
            evolution.ReworkRate, checks.ToDictionary(c => c.Id, c => c.Status));
        var history = (last?.Report.History ?? []).Where(p => p.At != point.At && (point.SprintId == null || p.SprintId != point.SprintId))
            .Append(point).TakeLast(30).ToArray();
        if (custom == null) notes.Add("Reguły domyślne. Architekt przygotuje zasady projektu przy planowaniu.");
        if (measured != checks.Count) notes.Add("Wynik uwzględnia wyłącznie zmierzone reguły.");
        var resultReport = new FitnessReport(report.At,sprintId,custom == null ? "baseline" : "architect",
            score,violations,regressions,structure,evolution,checks,history,notes,added?.Length,removed?.Length,drift);
        var previousSymbols = last?.Symbols;
        var api = symbols == null || previousSymbols != null && previousSymbols.Except(symbols).Any() ? previousSymbols : symbols;
        var snapshot = new Snapshot(resultReport,key,links ?? last?.Links,api,failures,report.SourceFingerprint,measurements);
        ct.ThrowIfCancellationRequested();
        policy.Document(root,custom == null);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, ReportPath), Markdown(resultReport));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(root, SnapshotPath), JsonSerializer.Serialize(snapshot, Json.OptionsWithoutIndent));
        state.FitnessAt = report.At;
        foreach (var check in checks.Where(c => c.Status == "FAIL"))
            report.GateErrors.Add($"Fitness {check.Id} — {check.Title}. Oczekiwano {check.Expectation}, wynik {check.Actual}.");
        return resultReport;

        Measurement Measure(FitnessRule rule)
        {
            var scope = structure.Modules.Where(m => rule.From == null || m.Name == rule.From).ToArray();
            switch (rule.Kind)
            {
                case "criticalVulnerabilities":
                    var total = report.Snyk.GetCompleteSeverityTotals();
                    if (total == null || total.Unspecified != 0
                        || total.Critical + total.High + total.Medium + total.Low != report.Snyk.FindingCount
                        || report.SnykCode.Status is not ("clean" or "findings"))
                        return new(null, "Potrzebne pełne wyniki obu skanów Snyk.");
                    var findings = report.SnykCode.Findings ?? [];
                    if (findings.Count != report.SnykCode.FindingCount
                        || findings.Any(f => f.Severity?.ToLowerInvariant() is not ("critical" or "high" or "medium" or "low")))
                        return new(null,"Brak pełnego zestawienia ważności Snyk Code.");
                    return new(total.Critical + findings.Count(f => f.Severity.Equals("critical",StringComparison.OrdinalIgnoreCase)),
                        "Snyk Code i zależności.", "Usuń zgłoszenia krytyczne i ponów skan.");
                case "apiCompatibility":
                    if (symbols == null || last?.Symbols == null) return new(null,"Potrzebne dwie kompletne analizy C#.");
                    return new(last.Symbols.Except(symbols).Count(),"Usunięte lub zmienione publiczne sygnatury C#.",
                        "Przywróć zgodny kontrakt lub zaplanuj migrację konsumentów.");
                case "churn":
                    return new(evolution.ChurnTasks == evolution.Tasks ? evolution.Added + evolution.Deleted : null,
                        $"Dodane i usunięte linie. Pomiar dla {evolution.ChurnTasks} z {evolution.Tasks} zadań.");
                case "changeImpact": return new(evolution.ChangeImpact,"Średnia liczba zmienionych modułów na zadanie.");
                case "reworkRate": return new(evolution.ReworkRate,"Udział zadań powiązanych z poprawkami.");
                case "defectDensity": return new(evolution.DefectDensity,"Powiązane zgłoszenia na 1000 niepustych linii kodu.");
                case "databaseOwnership" or "isolation" or "performanceP95" or "coverage" or "observability" or "adrCompliance" or "technology":
                    return measurements.TryGetValue(rule.Id, out var metric)
                        ? new(metric, "Pomiar z udanej weryfikacji zintegrowanego kodu.", "Sprawdź test reguły " + rule.Id + ".")
                        : new(null, $"Brak wyniku testu SF_FITNESS {rule.Id} dla tej wersji źródeł.");
            }
            if (!complete || scope.Length == 0) return new(null,"Brak pełnego grafu lub wskazanego modułu.");
            switch (rule.Kind)
            {
                case "cycles":
                    return new(structure.CyclicGroups,string.Join(", ",structure.Modules.Where(m => m.Cycle != null).Select(m => m.Name).Take(6)),
                        "Przerwij wzajemną zależność przez wydzielenie kontraktu.");
                case "stableDependencies":
                    return new(structure.StableViolations,Example(structure.Links.FirstOrDefault(l => l.StableViolation)),
                        "Sprawdź kierunek zależności od mniej stabilnego modułu.");
                case "forbiddenDependency":
                    if (!structure.Modules.Any(m => m.Name == rule.To)) return new(null,"Moduł docelowy nie występuje w grafie.");
                    var link = structure.Links.FirstOrDefault(l => l.From == rule.From && l.To == rule.To);
                    return new(link?.Count ?? 0,Example(link),"Przenieś zależność do dozwolonego kontraktu.");
                case "forbiddenNamespace":
                    if (scope[0].PublicApi == null) return new(null,"Reguła wymaga modułu C#.");
                    var uses = external.Where(u => u.Module == rule.From && (u.Namespace == rule.To
                        || u.Namespace.StartsWith(rule.To + ".",StringComparison.Ordinal))).ToArray();
                    return new(uses.Length,uses.Length == 0 ? null : $"{uses[0].File}:{uses[0].Line} · {uses[0].Namespace}",
                        "Odizoluj zewnętrzną bibliotekę za interfejsem.");
                default:
                    var values = scope.Select(m => (m.Name, Value: rule.Kind switch
                    {
                        "maxCe" => m.Ce, "distance" => m.Distance, "minCohesion" => m.Cohesion, "publicApi" => m.PublicApi, _ => (double?)null
                    })).Where(m => m.Value != null);
                    var extreme = Minimum(rule) ? values.DefaultIfEmpty().MinBy(m => m.Value) : values.DefaultIfEmpty().MaxBy(m => m.Value);
                    return new(extreme.Value,extreme.Name,"Sprawdź odpowiedzialność modułu i jego kontrakty.");
            }
        }
    }

    private static string? Example(ModuleLink? edge) => edge == null ? null : $"{edge.From} → {edge.To} · {edge.File}:{edge.Line}";

    private static FitnessCheck Result(FitnessRule rule, Measurement m)
    {
        var limit = rule.Limit ?? 0;
        var status = m.Value is not double value ? Missing
            : (Minimum(rule) ? value >= limit : value <= limit) ? "PASS" : rule.Severity == "error" ? "FAIL" : "WARNING";
        return new(rule.Id, rule.Title, rule.Kind, rule.Severity, status, Expectation(rule),
            m.Value is { } actual ? Format(actual) : null, m.Evidence,
            status is "FAIL" or "WARNING" ? m.Advice ?? "Sprawdź przekroczenie progu w zadaniach sprintu." : null);
    }

    // Capture bounded numeric observations before the normal verification log is truncated.
    internal static string[]? CaptureMarkers(string output)
    {
        if (!output.Contains("SF_FITNESS ", StringComparison.Ordinal)) return null;
        var lines = output.Split('\n').Where(line => line.Length <= 100 && line.StartsWith("SF_FITNESS ", StringComparison.Ordinal))
            .Where(line => line.TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var key, var value]
                && key.Length <= 48 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number) && number >= 0).Take(129).ToArray();
        return lines.Length > 128 ? [] : lines;
    }

    // Only numeric evidence from a successful host-run check of the integrated project.
    // No script, path, command or raw test output supplied by a rule enters the panel.
    private static Dictionary<string,double> Evidence(string root, IEnumerable<VerificationRecord> records, FitnessPolicy policy)
    {
        var result = new Dictionary<string,double>(StringComparer.Ordinal);
        foreach (var record in records.Where(r => r.Root == root && r.ExitCode == 0))
            foreach (var line in record.FitnessMarkers ?? (record.Output ?? "").Split('\n'))
            {
                if (!line.StartsWith("SF_FITNESS ", StringComparison.Ordinal)) continue;
                var parts = line.TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3 || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    || !double.IsFinite(value) || value < 0) continue;
                var rule = policy.Rules.FirstOrDefault(r => r.Id == parts[1]);
                if (rule == null || rule.Kind == "coverage" && value > 1) continue;
                if (!result.TryGetValue(rule.Id,out var prior) || (Minimum(rule) ? value < prior : value > prior))
                    result[rule.Id] = value;
            }
        return result;
    }

    private static string Markdown(FitnessReport result)
    {
        var b = new StringBuilder("# Architektura projektu\n\n");
        b.AppendLine($"{result.At:O} · {result.SprintId ?? "pomiar ręczny"} · {result.Source}");
        b.AppendLine($"\nSpełnione reguły wśród zmierzonych: {result.Score?.ToString() ?? "—"}%. Zmierzono {result.History[^1].Measured} z {result.Checks.Count}.\n");
        foreach (var note in result.Limitations.Concat(result.Structure.Limitations).Concat(result.Evolution.Limitations))
            b.AppendLine("- " + note);
        foreach (var check in result.Checks)
        {
            b.AppendLine($"\n## {check.Id} · {check.Title}\n\n{check.Status} · oczekiwano {check.Expectation} · wynik {check.Actual ?? "—"}");
            if (!string.IsNullOrEmpty(check.Evidence)) b.AppendLine("\n" + check.Evidence);
            if (check.Advice != null) b.AppendLine("\n" + check.Advice);
        }
        b.AppendLine("\n## Moduły\n\n| Moduł | Ca | Ce | I | A | D | Spójność |\n|---|---:|---:|---:|---:|---:|---:|");
        foreach (var m in result.Structure.Modules)
            b.AppendLine($"| {m.Name.Replace("|","\\|")} | {m.Ca} | {m.Ce} | {m.Instability:0.###} | {m.Abstractness:0.###} | {m.Distance:0.###} | {m.Cohesion:0.###} |");
        return b.ToString();
    }
}
