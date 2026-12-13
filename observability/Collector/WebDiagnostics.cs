using System.Diagnostics.Tracing;
using System.Globalization;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;

internal sealed record WebFault(
    DateTimeOffset At, string? TraceId, string ExceptionType, string? Method, string? Frame, bool Handled);

internal static class WebDiagnostics
{
    private const string Provider = "Microsoft-Diagnostics-DiagnosticSource";
    private const string Logging = "Microsoft-Extensions-Logging";
    private const string Kestrel = "Microsoft.AspNetCore.Server.Kestrel";
    private const string Handler = "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware";
    private const string DeveloperPage = "Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware";
    private const string Hosting = "Microsoft.AspNetCore.Hosting.UnhandledException";
    private const string Unhandled = "Microsoft.AspNetCore.Diagnostics.UnhandledException";
    private const string Handled = "Microsoft.AspNetCore.Diagnostics.HandledException";

    // The leading '-' disables the implicit payload. Never request the exception itself
    // (ToString includes the message and stack), URLs, headers, bodies or user data.
    private const string Fields = ":-Trace=*Activity.TraceId;Span=*Activity.SpanId;Method=httpContext.Request.Method;" +
        "Result=exception.HResult;Class=exception.TargetSite.DeclaringType.Name;Site=exception.TargetSite.Name";

    // Enabling the activity name makes ASP.NET Core establish the W3C Activity even
    // without an in-process tracer. We don't subscribe to request Start/Stop payloads.
    private const string Filters = "Microsoft.AspNetCore/Microsoft.AspNetCore.Hosting.HttpRequestIn:-\n" +
        "Microsoft.AspNetCore/" + Hosting + Fields + "\n" +
        "Microsoft.AspNetCore/" + Unhandled + Fields + "\n" +
        "Microsoft.AspNetCore/" + Handled + Fields;

    public static async Task ObserveAsync(int pid, Action<WebFault> onFault, CancellationToken ct)
    {
        var provider = new EventPipeProvider(Provider, EventLevel.Informational, 0x2,
            new Dictionary<string, string> { ["FilterAndPayloadSpecs"] = Filters });
        // Keyword 2 selects structured events, without formatted/JSON logging.
        // Only these ASP.NET Core error categories, never application loggers.
        var logging = new EventPipeProvider(Logging, EventLevel.Error, 0x2,
            new Dictionary<string, string> { ["FilterSpecs"] = $"{Kestrel}:4;{Handler}:4;{DeveloperPage}:4" });
        var config = new EventPipeSessionConfiguration([provider, logging], circularBufferSizeMB: 1,
            requestRundown: false, requestStackwalk: false);
        using var session = await new DiagnosticsClient(pid).StartEventPipeSessionAsync(config, ct);
        var matches = new Matches(onFault);
        // TraceEvent reads synchronously. Keep it off the collector's thread pool.
        var reader = Task.Factory.StartNew(() =>
        {
            using var source = new EventPipeEventSource(session.EventStream);
            source.Dynamic.All += ev =>
            {
                if (ev.ProviderName == Logging) ReadType(ev, matches);
                else ReadDiagnostic(ev, matches);
            };
            try { source.Process(); }
            catch (FormatException) { /* A killed process leaves an incomplete EventPipe block. */ }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            while (!reader.IsCompleted)
            {
                await Task.WhenAny(reader, Task.Delay(1000, ct));
                ct.ThrowIfCancellationRequested();
                matches.Flush();
            }
            await reader;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await session.StopAsync(stop.Token); }
            catch (Exception ex) when (ex is IOException or DiagnosticsClientException or OperationCanceledException or TimeoutException)
            {
                session.EventStream.Dispose();
            }
            try { await reader; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
        finally { matches.Flush(all: true); }
    }

    // The local EventPipe logging event can contain sensitive text. Only consume
    // its structured CLR TypeName. Never log the event or read message/argument fields.
    private static void ReadType(TraceEvent ev, Matches matches)
    {
        if (ev.EventName != "Message" ||
            (ev.PayloadByName("LoggerName"), ev.PayloadByName("EventId")) is not ((Kestrel, 13) or (Handler or DeveloperPage, 1)) ||
            ev.PayloadByName("ActivityTraceId") is not string { Length: 32 } trace || !trace.All(char.IsAsciiHexDigitLower) ||
            ev.PayloadByName("ActivitySpanId") is not string { Length: 16 } span || !span.All(char.IsAsciiHexDigitLower) ||
            ev.PayloadByName("Exception") is not IDictionary<string, object> error ||
            !error.TryGetValue("TypeName", out var raw) || raw is not string name || Identifier(name) is null)
            return;

        matches.Add(trace, span, name, null);
    }

    private static void ReadDiagnostic(TraceEvent ev, Matches matches)
    {
        if (ev.ProviderName != Provider || ev.EventName != "Event" ||
            ev.PayloadByName("SourceName") is not "Microsoft.AspNetCore" ||
            ev.PayloadByName("EventName") is not string name || name is not (Hosting or Unhandled or Handled) ||
            ev.PayloadByName("Arguments") is not IEnumerable<IDictionary<string, object>> args)
            return;

        string? trace = null, span = null, method = null, type = null, site = null, result = null;
        foreach (var arg in args)
        {
            if (!arg.TryGetValue("Key", out var key) || !arg.TryGetValue("Value", out var raw) || raw is not string value)
                continue;
            switch (key)
            {
                case "Trace" when value.Length == 32 && value.All(char.IsAsciiHexDigitLower): trace = value; break;
                case "Span" when value.Length == 16 && value.All(char.IsAsciiHexDigitLower): span = value; break;
                case "Method" when value is "GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "PATCH" or "OPTIONS" or "TRACE" or "CONNECT":
                    method = value; break;
                case "Result": result = value; break;
                case "Class": type = Identifier(value); break;
                case "Site": site = Identifier(value); break;
            }
        }
        var frame = type != null && site != null ? type + "." + site : site ?? type;
        matches.Add(trace, span, null, new WebFault(ev.TimeStamp.ToUniversalTime(), trace, Family(result), method, frame, name == Handled));
    }

    // Either provider can arrive first. Match only on the exact W3C request
    // (not the whole trace). Without a matching log, retain the diagnostic code.
    private sealed class Matches(Action<WebFault> emit)
    {
        private readonly Dictionary<(string, string), (long Tick, string? Name, WebFault? Fault)> pending = [];

        public void Add(string? trace, string? span, string? name, WebFault? fault)
        {
            lock (pending)
            {
                if (trace == null || span == null)
                {
                    if (fault != null) emit(fault);
                    return;
                }
                var key = (trace, span);
                if (pending.Remove(key, out var previous))
                {
                    if ((fault ?? previous.Fault) is { } hit && (name ?? previous.Name) is { } exact)
                    {
                        emit(hit with { ExceptionType = exact });
                        return;
                    }
                    if (previous.Fault != null) emit(previous.Fault);
                }
                if (pending.Count >= 256) Flush(all: true);
                pending[key] = (Environment.TickCount64, name, fault);
            }
        }

        public void Flush(bool all = false)
        {
            lock (pending)
            {
                var cutoff = Environment.TickCount64 - 1000;
                foreach (var (key, entry) in pending)
                {
                    if (!all && entry.Tick > cutoff) continue;
                    pending.Remove(key);
                    if (entry.Fault != null) emit(entry.Fault);
                }
            }
        }
    }

    private static string? Identifier(string value) =>
        value.Length is > 0 and <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '<' or '>' or '$' or '`' or '+' or '|')
            ? value : null;

    // DiagnosticSource property projections cannot call GetType(). A custom exception
    // can share an HRESULT with a framework exception, so keep the code visible.
    private static string Family(string? value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hr)) return "Exception";
        var family = (uint)hr switch
        {
            0x80131509 => nameof(InvalidOperationException),
            0x80004003 => nameof(NullReferenceException),
            0x80070057 => nameof(ArgumentException),
            0x80131502 => nameof(ArgumentOutOfRangeException),
            0x80131537 => nameof(FormatException),
            0x80131505 => nameof(TimeoutException),
            0x8013153B => nameof(OperationCanceledException),
            0x80131500 => nameof(Exception),
            0x80131501 => nameof(SystemException),
            0x80131508 => nameof(IndexOutOfRangeException),
            0x80131515 => nameof(NotSupportedException),
            0x80131622 => nameof(ObjectDisposedException),
            0x80131620 => nameof(IOException),
            0x80070002 => nameof(FileNotFoundException),
            0x80070005 => nameof(UnauthorizedAccessException),
            _ => "HRESULT"
        };
        return $"{family} (0x{hr:X8})";
    }
}
