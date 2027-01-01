using System.Globalization;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

/// <summary>Lossy Dev-only hints for a project repair. Never forward a log line or pair concurrent requests.</summary>
internal static partial class IntegrationEvidence
{
    private const string Missing = "Dev outbound HTTP evidence unavailable in the bounded archive window. "
        + "This does not establish whether a request was sent or a document created. Never retry a write on this basis.";
    private const int MaxGroups = 12;

    public static string Describe(FactoryStore store, ProjectState state, WorkItem task)
    {
        var report = (from receipt in state.Feedback.Receipts
                      from decision in receipt.Decisions
                      where decision.Outcome == FeedbackOutcome.Accepted && decision.TaskIds.Contains(task.Id)
                      from note in receipt.Notes
                      where note.Id == decision.NoteId && note.Submission is { Kind: "bug", ReplyTo: null }
                      select (DateTimeOffset?)note.Submission!.CreatedAt).Max();
        var ticket = state.Bugs.Where(b => b.AppliesToTask(task.Id) && b.Status != BugStatus.Resolved)
            .MaxBy(b => b.CreatedAt);
        var end = report ?? ticket?.CreatedAt ?? task.StartTask ?? DateTimeOffset.UtcNow;
        var session = ticket?.LogSessionId ?? state.Runtime.SessionId;
        if (!Guid.TryParseExact(session, "N", out _)) return Missing;

        try
        {
            // RuntimeLogArchive caps the tail at 512 KiB and rejects linked paths. No workspace search.
            var lines = RuntimeLogArchive.Recent(store, state.Name, session, 1500);
            var events = Signals(lines, end).GroupBy(x => x)
                .OrderByDescending(g => g.Key.Window).ThenByDescending(g => g.Count())
                .Take(MaxGroups).Select(g => string.Create(CultureInfo.InvariantCulture,
                    $"{g.Key.Window:yyyy-MM-dd HH:mm}Z {g.Key.Signal} count={g.Count()}")).ToArray();
            if (events.Length == 0) return Missing;
            return "Dev outbound HttpClient log hints only, up to one hour before the report or task, "
                + "15-minute UTC buckets. Partial counts of independent dispatch and response-header records. "
                + "These can include local or unrelated services. No pairing, provider attribution or proof of a side effect. "
                + "Never retry a write on this basis.\n" + string.Join('\n', events);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return Missing;
        }
    }

    private static IEnumerable<(DateTime Window, string Signal)> Signals(List<RuntimeLogLine> lines, DateTimeOffset end)
    {
        for (var i = 0; i < lines.Count; ++i)
        {
            var line = lines[i];
            if (line.At > end || end - line.At > TimeSpan.FromHours(1) || line.Text is null) continue;
            var header = ClientHandler().Match(line.Text);
            if (!header.Success) continue;
            var message = line.Text.AsSpan(header.Length).Trim();
            if (message.IsEmpty)
            {
                // Default .NET console format writes the category and message on two adjacent lines.
                if (i + 1 >= lines.Count) continue;
                var next = lines[i + 1];
                if (next.Service != line.Service || next.Stream != line.Stream || next.At < line.At
                    || next.At > end || next.At - line.At > TimeSpan.FromSeconds(1)) continue;
                message = next.Text.AsSpan().Trim();
            }
            var send = header.Groups[1].Value == "100";
            var token = (send ? Dispatch() : Response()).Match(message.ToString());
            if (!token.Success) continue;
            var at = line.At.UtcDateTime;
            var window = new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute / 15 * 15, 0, DateTimeKind.Utc);
            var signal = (send ? "dispatch " : "response-headers ") + token.Groups[1].Value;
            if (send && Uri.TryCreate(token.Groups[2].Value, UriKind.Absolute, out var uri)
                && (uri.AbsolutePath.EndsWith("/invoices", StringComparison.OrdinalIgnoreCase)
                    || uri.AbsolutePath.EndsWith("/invoices.json", StringComparison.OrdinalIgnoreCase)))
                signal += " invoice collection";
            yield return (window, signal);
        }
    }

    // Only the transport handler. ASP.NET inbound requests and LogicalHandler wrappers are not responses.
    [GeneratedRegex(@"^\s*info: System\.Net\.Http\.HttpClient\.[^\r\n]{1,256}\.ClientHandler\[(100|101)\]")]
    private static partial Regex ClientHandler();
    [GeneratedRegex(@"\ASending HTTP request (GET|HEAD|POST|PUT|PATCH|DELETE|OPTIONS) (https?://\S+)\z")]
    private static partial Regex Dispatch();
    [GeneratedRegex(@"\AReceived HTTP response headers after [0-9]{1,10}(?:[.,][0-9]{1,9})?ms - ([1-5][0-9]{2})\z")]
    private static partial Regex Response();
}
