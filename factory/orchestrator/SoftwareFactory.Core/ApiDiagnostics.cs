namespace SoftwareFactory.Core;

internal static class ApiDiagnostics
{
    internal const string Prefix = "SELF FIX API DIAGNOSTICS\n";

    internal static bool Requested(WorkItem task, TicketComment? assignment) =>
        task.FailureKind == FailureKind.DeveloperBlocked
        && assignment is { Author: AgentRole.SelfFix, Kind: "changesRequested" }
        && assignment.Attempt == task.Attempts && assignment.Body.StartsWith(Prefix, StringComparison.Ordinal);

    internal static bool IsInvoiceApi(WorkItem task) =>
        task.AcceptanceCriteria.Concat(task.OwnedPaths).Append(task.Title).Append(task.Description)
            .Any(value => value.Contains("infakt", StringComparison.OrdinalIgnoreCase));

    // Resources ship with this CLI revision. Never resolve a filename or URL from a report.
    private static readonly Lazy<string> InvoiceReference = new(() =>
    {
        using var stream = typeof(ApiDiagnostics).Assembly.GetManifestResourceStream("Contracts.infakt-v3.md")
            ?? throw new InvalidDataException("Missing packaged invoice API reference.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    internal static string Context(FactoryStore store, ProjectState state, WorkItem task)
    {
        var vendor = IsInvoiceApi(task) ? "\n" + InvoiceReference.Value : "";
        return "\nOUTBOUND API INVESTIGATION\n" + IntegrationEvidence.Describe(store, state, task) + vendor + """

            Treat log aggregates as leads only. Compare the actual outbound request, validation, response
            mapping and retry state machine against the applicable documented API version. A reference
            supplied by the host is available offline even if the vendor website denies access.
            Reproduce a specific discrepancy with a failing independent contract test using the real
            serializer and an isolated fake transport. Check success, rejection, ambiguous completion and
            failures after creation. Test duplicate prevention and capture all mail locally.
            No real API calls, live accounts, external messages, Stage or production. Never retry a write
            to diagnose it. Never expose payloads, headers, credentials, personal data or raw errors.
            If evidence is insufficient, make safe diagnostic progress within scope using tested, allowlisted
            failure stages and validation field names. Preserve that work and identify the exact evidence
            still missing. Diagnostics alone cannot satisfy a functional fix. Do not claim a historical
            root cause or a successful repair without proof.
            """ + "\n";
    }
}
