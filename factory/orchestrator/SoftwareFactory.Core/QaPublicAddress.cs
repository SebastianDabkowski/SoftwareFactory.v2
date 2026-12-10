using System.Net;

namespace SoftwareFactory.Core;

/// <summary>Configured public origin for application previews, independent of the panel host.</summary>
public static class QaPublicAddress
{
    public static Uri Create(string? configured, string? environment, string project)
    {
        var value = string.IsNullOrWhiteSpace(configured) ? environment : configured;
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Public application origin is not configured. Set FACTORY_PUBLIC_ORIGIN or publicAppOrigin, for example https://factory.example.com.");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) ||
            !(origin.Scheme == Uri.UriSchemeHttps || origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback) ||
            !string.IsNullOrEmpty(origin.UserInfo) || origin.AbsolutePath != "/" || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment))
            throw new InvalidDataException("Public application origin must be an HTTPS origin without a path, credentials, query or fragment (HTTP is allowed only on loopback).");
        return new Uri(origin, $"/app/{FactoryStore.ValidateId(project)}/dev/");
    }

    internal static Uri CreateFixture(string? configured, Uri preview)
    {
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var origin)
            || !(origin.Scheme == Uri.UriSchemeHttps || origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback && preview.IsLoopback)
            || origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0
            || origin.Authority.Equals(preview.Authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Configure FACTORY_QA_FIXTURE_ORIGIN as a separate HTTPS origin for the QA CSV fixture.");
        return new Uri(origin, preview.AbsolutePath + QaPreviewHost.DemoCsvPath);
    }

    private static string CandidateHeader(HttpResponseMessage response, string session)
    {
        if (!response.Headers.TryGetValues("X-Factory-QA-Session", out var values)) return "missing";
        var entries = values.SelectMany(value => value.Split(',')).ToArray();
        if (entries.Length != 1) return "multiple values";
        return entries[0] == session ? "matched" : "different session";
    }

    public static async Task VerifyAsync(Uri url, string session, CancellationToken ct, string? mediaType = null, string? requestOrigin = null)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (requestOrigin is not null) request.Headers.Add("Origin", requestOrigin);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var state = CandidateHeader(response, session);
            if (response.StatusCode != HttpStatusCode.OK || state != "matched")
            {
                var message = $"Public QA preview {url} failed verification (HTTP {(int)response.StatusCode}; session header: {state}).";
                var router = Environment.GetEnvironmentVariable("FACTORY_QA_ROUTER_ORIGIN");
                if (requestOrigin is null && Uri.TryCreate(router, UriKind.Absolute, out var origin) && origin.IsLoopback
                    && (origin.Scheme is "http" or "https") && string.IsNullOrEmpty(origin.UserInfo))
                {
                    try
                    {
                        using var local = await client.GetAsync(new Uri(origin, url.PathAndQuery), HttpCompletionOption.ResponseHeadersRead, ct);
                        message += $" Local router: HTTP {(int)local.StatusCode}; session header: {CandidateHeader(local, session)}.";
                    }
                    catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        message += " Local router: no response.";
                    }
                }
                throw new IOException(message);
            }
            if (mediaType is not null && response.Content.Headers.ContentType?.MediaType != mediaType)
                throw new IOException($"Public QA preview {url} did not return the expected content type {mediaType}.");
            if (requestOrigin is not null && (!response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowed)
                || !allowed.SequenceEqual([requestOrigin], StringComparer.Ordinal)))
                throw new IOException($"Public QA fixture {url} did not allow the preview origin {requestOrigin} via CORS.");
        }
        catch (HttpRequestException ex) { throw new IOException($"Cannot reach public QA preview {url}: {ex.Message}", ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"Public QA preview {url} did not respond within 15 seconds."); }
    }
}
