using System.Security.Cryptography;
using System.Text.Json;

namespace SoftwareFactory.Core;

/// <summary>Allow one recheck of the same rejected deployment, including across restarts.</summary>
internal static class DeploymentReviewProgress
{
    public static string Fingerprint(string root, LocalDeployment deployment)
    {
        // WorkspaceManager omits build output and sprint communication. Fitness is also
        // regenerated on every sprint, even if no deployable file changed.
        var files = WorkspaceManager.Hashes(root,
            path => !path.Equals(FitnessEngine.ReportPath, StringComparison.OrdinalIgnoreCase), default);
        var candidate = new
        {
            host = typeof(DeploymentReviewProgress).Module.ModuleVersionId,
            files = files.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            deployment
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(candidate, Json.OptionsWithoutIndent)));
    }

    public static bool RequiresChange(DeploymentStage stage, string fingerprint) =>
        stage.IdenticalReviewRejections >= 2 && stage.RejectedCandidateHash == fingerprint;

    public static void RecordRejection(DeploymentStage stage, string fingerprint)
    {
        stage.IdenticalReviewRejections = stage.RejectedCandidateHash == fingerprint ? stage.IdenticalReviewRejections + 1 : 1;
        stage.RejectedCandidateHash = fingerprint;
    }

    public static void Clear(DeploymentStage stage)
    {
        stage.RejectedCandidateHash = null;
        stage.IdenticalReviewRejections = 0;
    }
}
