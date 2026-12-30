using System.Net.Sockets;
using System.Text.Json;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaIntegrationBindingTests
{
    [Fact]
    public void AmbiguousBackendOrDifferentSocketAddressCannotReceiveProof()
    {
        var backend = new LocalService("backend", new("node", ["app.js"]), "http://127.0.0.1:5080/api/health");
        var front = new LocalService("frontend", new("node", ["ui.js"]), "http://127.0.0.1:5173/") { BrowserEntryPoint = true };
        Assert.True(QaIntegrationStubs.HasSingleApi([front, backend], backend));
        foreach (var alias in new[] { "API", "stage-backend", "Backend" })
            Assert.False(QaIntegrationStubs.HasSingleApi([front, backend with { Name = alias }, backend], backend));
        foreach (var other in new[]
        {
            backend with { HealthUrl = "http://localhost:5080/" },
            backend with { HealthUrl = "http://[::1]:5080/" },
            backend with { HealthUrl = "https://127.0.0.1:5080/" },
            backend with { BrowserEntryPoint = true }
        }) Assert.False(QaIntegrationStubs.HasSingleApi([other, front], other));
    }

    [Fact]
    public async Task PrivateProofIsFreshPerConnectionAndDiesWithTheLease()
    {
        if (!OperatingSystem.IsLinux()) return;
        var count = 0;
        string path;
        await using (var binding = new QaIntegrationBinding(_ =>
        {
            if (++count == 2) throw new IOException("fixture-secret");
            return Task.FromResult<object>(new { version = 1, verified = true, session = "fixture-" + count });
        }))
        {
            path = binding.SocketPath;
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(path)!));
            Assert.Equal("fixture-1", (await Query(path)).GetProperty("session").GetString());
            var denied = await Query(path);
            Assert.False(denied.GetProperty("verified").GetBoolean());
            Assert.DoesNotContain("fixture-secret", denied.ToString());
            Assert.Equal("fixture-3", (await Query(path)).GetProperty("session").GetString());
        }
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        await Assert.ThrowsAsync<SocketException>(() => Query(path));
    }

    [Fact]
    public async Task SeparateLeasesHaveSeparateEvidenceEvenDuringParallelReview()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var a = new QaIntegrationBinding(_ => Task.FromResult<object>(new { session = "one" }));
        await using var b = new QaIntegrationBinding(_ => Task.FromResult<object>(new { session = "two" }));
        var replies = await Task.WhenAll(Query(a.SocketPath), Query(b.SocketPath));
        Assert.Equal("one", replies[0].GetProperty("session").GetString());
        Assert.Equal("two", replies[1].GetProperty("session").GetString());
    }

    private static async Task<JsonElement> Query(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
        using var input = new NetworkStream(socket);
        return await JsonSerializer.DeserializeAsync<JsonElement>(input, cancellationToken: timeout.Token);
    }
}
