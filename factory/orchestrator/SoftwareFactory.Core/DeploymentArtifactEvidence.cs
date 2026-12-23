using System.Security.Cryptography;
using System.Text;

namespace SoftwareFactory.Core;

public sealed partial class FactoryOrchestrator
{
    // Keep host evidence out of the candidate. A clean workspace alone cannot prove
    // that legacy browser data in the accepted checkout was left untouched.
    internal sealed class DeploymentArtifactEvidence
    {
        internal sealed record Manifest(string File, int Entries, string Sha256);
        internal sealed record Comparison(string Checkout, Manifest Before, Manifest After, int Added, int Changed, int Removed);
        internal sealed record Report(string RunId, string Scope, Comparison[] Inventories,
            Manifest StageSource, int ForbiddenStageEntries, bool Passed);

        private readonly string runId = Guid.NewGuid().ToString("N");
        private readonly string directory;
        private readonly List<(string Label, string Root, SortedDictionary<string, string?> Files, Manifest Before)> baselines = [];
        private Manifest? stage;
        private int forbidden;

        public static DeploymentArtifactEvidence Begin(FactoryStore store, string project, string workspace) =>
            new(store, project, workspace);

        private DeploymentArtifactEvidence(FactoryStore store, string project, string workspace)
        {
            var accepted = store.ProjectPath(project);
            directory = FactoryStore.SafePath(accepted, $".factory/history/deployment-artifacts/{runId}");
            Add("accepted", accepted);
            if (Path.GetRelativePath(accepted, workspace) != ".") Add("candidate", workspace);

            void Add(string label, string root)
            {
                var files = Inventory(root);
                baselines.Add((label, root, files, Save(label + "-before.json", files, files.Count)));
            }
        }

        // Use the hashes returned by CopySource, not a reconstruction after the probe.
        public void RecordStage(Dictionary<string, string> sourceHashes)
        {
            if (stage is not null) throw new InvalidOperationException("Stage source manifest already recorded.");
            stage = Save("stage-source.json", new SortedDictionary<string, string>(sourceHashes, StringComparer.Ordinal), sourceHashes.Count);
            forbidden = sourceHashes.Keys.Count(IsTestArtifact);
            if (forbidden > 0) Complete(); // Persist the finding and reject before running anything from this snapshot.
        }

        public Report Complete()
        {
            if (stage is null) throw new InvalidOperationException("Missing stage source manifest.");
            var inventories = baselines.Select(checkout =>
            {
                var before = checkout.Files;
                var after = Inventory(checkout.Root);
                return new Comparison(checkout.Label, checkout.Before, Save(checkout.Label + "-after.json", after, after.Count),
                    after.Keys.Count(path => !before.ContainsKey(path)),
                    after.Count(item => before.TryGetValue(item.Key, out var hash) && item.Value != hash),
                    before.Keys.Count(path => !after.ContainsKey(path)));
            }).ToArray();
            var report = new Report(runId, "Checkout-relative SHA-256 of .e2e-data, test databases and SQLite sidecars; actual stage source snapshot",
                inventories, stage, forbidden, forbidden == 0 && inventories.All(i => i.Added + i.Changed + i.Removed == 0));
            FactoryStore.AtomicWrite(FactoryStore.SafePath(directory, "report.json"), Json.Serialize(report));
            if (!report.Passed)
                throw new RevisionRequiredException($"Deployment altered or staged test artifacts. Use external temporary storage and preserve existing data. {Json.Serialize(report)}");
            return report;
        }

        private Manifest Save<T>(string name, T entries, int count)
        {
            var text = Json.Serialize(entries);
            FactoryStore.AtomicWrite(FactoryStore.SafePath(directory, name), text);
            return new(name, count, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        }

        private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        {
            ".factory", ".git", ".pi", "node_modules", "bin", "obj", ".artifacts", "coverage", ".next", "build", "dist"
        };

        private static SortedDictionary<string, string?> Inventory(string root)
        {
            var entries = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            Walk(new DirectoryInfo(FactoryStore.SafePath(root, ".")));
            return entries;

            void Walk(DirectoryInfo folder)
            {
                foreach (var item in folder.EnumerateFileSystemInfos("*", options))
                {
                    var path = Path.GetRelativePath(root, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    if (item is DirectoryInfo child)
                    {
                        if (Excluded.Contains(item.Name)) continue;
                        if (item.Name.Equals(".e2e-data", StringComparison.OrdinalIgnoreCase)) entries.Add(path + "/", null);
                        Walk(child);
                    }
                    else if (IsTestArtifact(path))
                    {
                        using var stream = File.OpenRead(FactoryStore.SafePath(root, path));
                        entries.Add(path, Convert.ToHexString(SHA256.HashData(stream)));
                    }
                }
            }
        }

        private static bool IsTestArtifact(string path)
        {
            var parts = path.ToLowerInvariant().Split('/');
            if (parts.Contains(".e2e-data")) return true;
            var name = parts[^1];
            var sidecar = name.EndsWith("-wal", StringComparison.Ordinal) || name.EndsWith("-shm", StringComparison.Ordinal)
                || name.EndsWith("-journal", StringComparison.Ordinal);
            if (sidecar) name = name[..name.LastIndexOf('-')];
            if (Path.GetExtension(name) is not (".db" or ".db3" or ".sqlite" or ".sqlite3")) return false;
            if (sidecar) return true;
            if (parts.Any(p => p is "fixture" or "fixtures" or "__fixtures__")) return false;
            return parts.Any(p => p is "test" or "tests" or "e2e")
                || Path.GetFileNameWithoutExtension(name).Split('-', '.', '_').Any(p => p is "test" or "tests" or "e2e");
        }
    }
}
