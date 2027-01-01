using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class IntegrationEvidenceTests
{
    private static readonly DateTimeOffset ReportedAt = new(2027, 1, 1, 19, 43, 28, TimeSpan.FromHours(1));
    private const string Category = "info: System.Net.Http.HttpClient.PrivateName.ClientHandler";
    private const string Response = "Received HTTP response headers after 138.8452ms - 422";

    private static ProjectState Report(Fixture f)
    {
        var state = f.Store.Load("proj1");
        state.Runtime.SessionId = Guid.NewGuid().ToString("N");
        state.Feedback.Receipts.Add(new FeedbackReceipt
        {
            Notes = [new FeedbackNote("note", "Private description")
            {
                Submission = new PanelSubmission("PrivateIdentifier", "bug", "Private title", "Private content", ReportedAt, null)
            }],
            Decisions = [new() { NoteId = "note", Outcome = FeedbackOutcome.Accepted, TaskIds = [f.Plan.Tasks[0].Id] }]
        });
        state.Bugs.Add(new() { TaskId = f.Plan.Tasks[0].Id, CreatedAt = ReportedAt.AddMinutes(22) });
        return state;
    }

    private static Task Log(Fixture f, ProjectState state, string text, int minutes = -1, string stream = "stdout") =>
        RuntimeLogArchive.AppendAsync(f.Store, state.Name, state.Runtime.SessionId!,
            new RuntimeLogLine("PrivateEvent", ReportedAt.AddMinutes(minutes), "PrivateService", stream, text, false));

    [Fact]
    public async Task OnlyClosedSetOfOutboundSignalsBeforeOwnerReport()
    {
        using var f = new Fixture();
        var state = Report(f);
        await Log(f, state, Category + "[100]");
        await Log(f, state, "      Sending HTTP request POST https://private.test/secret?token=hidden");
        await Log(f, state, Category + "[101] " + Response);
        await Log(f, state, Category + "[101]");
        await Log(f, state, "      " + Response);
        await Log(f, state, Category + "[101] " + Response, 1);
        await Log(f, state, Category + "[101] " + Response, -61);
        await Log(f, state, Category + "[101] " + Response + " INJECT");
        await Log(f, state, Category + "[100] Sending HTTP request CUSTOM https://private.test/");
        var result = IntegrationEvidence.Describe(f.Store, state, f.Plan.Tasks[0]);
        Assert.Contains("No pairing", result);
        Assert.Equal(["2027-01-01 18:30Z dispatch POST count=1", "2027-01-01 18:30Z response-headers 422 count=2"],
            result.Split('\n').Skip(1).Order().ToArray());
        Assert.DoesNotContain("Private", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(state.Runtime.SessionId!, result);
    }

    [Fact]
    public async Task InvoiceCollectionIsRecognizedWithoutAttributingIndependentStatuses()
    {
        using var f = new Fixture();
        var state = Report(f);
        await Log(f, state, Category + "[100]", -25);
        await Log(f, state, "      Sending HTTP request GET https://private.test/api/v3/health?uri=/invoices", -25);
        await Log(f, state, Category + "[101]", -25);
        await Log(f, state, "      Received HTTP response headers after 35ms - 200", -25);
        foreach (var suffix in new[] { ".json", ".json?secret=hidden", "", "?secret=hidden", ".json" })
        {
            await Log(f, state, Category + "[100]", -9);
            await Log(f, state, "      Sending HTTP request POST https://private.test/api/v3/invoices" + suffix, -9);
            await Log(f, state, Category + "[101]", -9);
            await Log(f, state, "      " + Response, -9);
        }
        var result = IntegrationEvidence.Describe(f.Store, state, f.Plan.Tasks[0]);
        Assert.Equal([
            "2027-01-01 18:15Z dispatch GET count=1",
            "2027-01-01 18:15Z response-headers 200 count=1",
            "2027-01-01 18:30Z dispatch POST invoice collection count=5",
            "2027-01-01 18:30Z response-headers 422 count=5"
        ], result.Split('\n').Skip(1).Order().ToArray());
    }

    [Fact]
    public async Task InboundRequestsFreeTextAndMismatchedContinuationsAreNotTransportResponses()
    {
        using var f = new Fixture();
        var state = Report(f);
        await Log(f, state, "Request finished HTTP/1.1 POST https://private.test/invoices - 403");
        await Log(f, state, "info: Microsoft.AspNetCore.Hosting.Diagnostics[101]");
        await Log(f, state, Response);
        await Log(f, state, "info: System.Net.Http.HttpClient.PrivateName.LogicalHandler[101]");
        await Log(f, state, "End processing HTTP request after 17ms - 503");
        await Log(f, state, Category + "[101]");
        await Log(f, state, Response, stream: "stderr");
        await Log(f, state, Category + "[101]", -5);
        await Log(f, state, Response);
        await Log(f, state, "user text " + Category + "[101] " + Response);
        var result = IntegrationEvidence.Describe(f.Store, state, f.Plan.Tasks[0]);
        Assert.Contains("unavailable", result);
        Assert.DoesNotContain("403", result);
        Assert.DoesNotContain("422", result);
        Assert.DoesNotContain("503", result);
    }

    [Fact]
    public async Task MissingInvalidTruncatedAndUnrelatedArchivesFailClosed()
    {
        using var f = new Fixture();
        var state = Report(f);
        var task = f.Plan.Tasks[0];
        var missing = IntegrationEvidence.Describe(f.Store, state, task);
        Assert.Contains("unavailable", missing);
        await Log(f, state, Category + "[101] " + Response);
        var session = state.Runtime.SessionId!;
        state.Runtime.SessionId = "../private";
        Assert.Equal(missing, IntegrationEvidence.Describe(f.Store, state, task));
        state.Runtime.SessionId = Guid.NewGuid().ToString("N");
        Assert.Equal(missing, IntegrationEvidence.Describe(f.Store, state, task));
        state.Bugs[0].LogSessionId = session;
        Assert.Contains("422", IntegrationEvidence.Describe(f.Store, state, task));
        var path = RuntimeLogArchive.PathFor(f.Store, state.Name, session);
        await File.AppendAllTextAsync(path, new string('x', 512 * 1024) + "\n{\"partial\":");
        Assert.Equal(missing, IntegrationEvidence.Describe(f.Store, state, task));
    }

    [Fact]
    public async Task OutputSizeBoundedEvenWithManyStatuses()
    {
        using var f = new Fixture();
        var state = Report(f);
        for (var code = 400; code < 450; ++code)
            await Log(f, state, $"{Category}[101] Received HTTP response headers after 3ms - {code}");
        var result = IntegrationEvidence.Describe(f.Store, state, f.Plan.Tasks[0]);
        Assert.Equal(13, result.Split('\n').Length);
        Assert.True(result.Length < 1000);
    }
}
