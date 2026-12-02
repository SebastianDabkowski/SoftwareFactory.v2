namespace SoftwareFactory.Core;

public static class FactoryMetadata
{
    public static bool IsSprintCommunicationPath(string path) => path.Equals("docs/feedback.md", StringComparison.OrdinalIgnoreCase)
        || path.Equals("docs/application-version.json", StringComparison.OrdinalIgnoreCase)
        || path.Equals(CompletionReport.RelativePath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(CodeQualityEngine.ReportPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(CodeQualityEngine.JsonPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals("docs/feedback", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("docs/feedback/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("docs/summary-sprint", StringComparison.OrdinalIgnoreCase);
}
