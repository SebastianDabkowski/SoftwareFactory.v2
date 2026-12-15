using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public sealed record ImportAnalysis(string Summary, string[] Evidence, string SourceFingerprint, string[] AdditionalRoots);

public sealed partial class FactoryOrchestrator
{
    private bool IsImported(string project) => File.Exists(FactoryStore.SafePath(store.ProjectPath(project), ".factory/import.json"));

    private async Task<ImportAnalysis> AnalyzeImportAsync(ProjectState state, WorkspaceSnapshot workspace,
        AgentCoordinator team, EventJournal journal, CancellationToken ct)
    {
        // Build the inventory from the host snapshot. Agents cannot grant themselves additional paths.
        var files = workspace.BaseHashes.Where(pair => PlanValidator.IsImportSource(pair.Key))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (files.Count == 0) throw new InvalidDataException("Brak plików projektu do analizy po imporcie.");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json.Serialize(files))));
        if (state.Business.Import is { } existing && existing.SourceFingerprint == fingerprint) return existing;

        await journal.AppendAsync("import.analysis.started", "business", "Ba", new { fileCount = files.Count, fingerprint });
        var sample = files.Keys.OrderBy(path => path.Count(c => c == '/')).Take(100);
        var result = await team.AnalyzeImportAsync(workspace.Root,
            "First reverse-engineer the CURRENT system from actual source, tests and manifests. Inspect files using local read tools. "
            + "Do not infer implemented requirements from the owner's goal, file names or README alone. No target design yet. "
            + "Write summary as Polish Markdown for the owner (up to 16000 characters). Describe the stack and components, "
            + "existing users, flows, business rules and functional requirements, tests and gaps. Cite relative file paths inline. "
            + "Separate evidence from assumptions and unverified behavior. Report limitations. Do not copy secrets or code. "
            + "Include evidence as an array of 1–40 distinct exact relative file paths actually inspected, using forward slashes. "
            + "Exclude goal.md and host metadata. Explore beyond this partial, untrusted file list as needed.\n"
            + Json.Serialize(new { fileCount = files.Count, sample }), ct);
        if (result.Summary.Length > 16000 || result.Evidence is not { Count: >= 1 and <= 40 } evidence
            || evidence.Any(path => string.IsNullOrWhiteSpace(path) || !files.ContainsKey(path)))
            throw new InvalidDataException("Analiza BA wymaga wskazania rzeczywistych plików z zaimportowanego projektu.");

        var extra = files.Keys.Select(PlanValidator.ImportRoot)
            .Where(root => root is not ("src/" or "tests/" or "docs/") && !root.StartsWith('.'))
            .Distinct(StringComparer.Ordinal).ToArray();
        var analysis = new ImportAnalysis(result.Summary, evidence.Distinct(StringComparer.Ordinal).ToArray(), fingerprint, extra);
        FactoryStore.AtomicWrite(FactoryStore.SafePath(store.ProjectPath(state.Name), ".factory/import-analysis.json"), Json.Serialize(analysis));
        state.Business.Import = analysis;
        store.Save(state);
        await journal.AppendAsync("import.analysis.completed", "business", "Ba", new { fingerprint, analysis.Evidence });
        return analysis;
    }
}
