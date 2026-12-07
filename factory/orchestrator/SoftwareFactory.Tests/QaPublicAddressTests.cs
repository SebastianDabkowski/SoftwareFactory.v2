using System.Net;
using System.Net.Sockets;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPublicAddressTests
{
    [Fact]
    public void UsesConfiguredApplicationOriginAndRejectsUnsafeOrMissingOrigins()
    {
        Assert.Equal("https://factory.example.com/app/CRM-v1/dev/", QaPublicAddress.Create("https://factory.example.com", null, "CRM-v1").ToString());
        Assert.Equal("https://factory.example.com/app/CRM-v1/dev/", QaPublicAddress.Create("https://factory.example.com", "https://other.example", "CRM-v1").ToString());
        Assert.Equal("https://other.example/app/CRM-v1/dev/", QaPublicAddress.Create(null, "https://other.example", "CRM-v1").ToString());
        Assert.Throws<InvalidOperationException>(() => QaPublicAddress.Create(null, null, "CRM-v1"));
        Assert.Throws<InvalidDataException>(() => QaPublicAddress.Create("http://example.com", null, "CRM-v1"));
        Assert.Throws<InvalidDataException>(() => QaPublicAddress.Create("https://factory.example.com/app/", null, "CRM-v1"));
        Assert.Throws<InvalidDataException>(() => QaPublicAddress.Create("https://user:password@factory.example.com", null, "CRM-v1"));
    }

    [Theory]
    [InlineData("matched")]
    [InlineData("missing")]
    [InlineData("different session")]
    [InlineData("multiple values")]
    public async Task PublicProbeRequiresTheExactCandidateSession(string expected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            var header = "X-Factory-QA-Session: " + new string('a', 32) + "\r\n";
            var headers = expected switch
            {
                "matched" => header,
                "missing" => "",
                "different session" => "X-Factory-QA-Session: " + new string('b', 32) + "\r\n",
                _ => header + header,
            };
            var response = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response);
        });
        var url = QaPublicAddress.Create($"http://127.0.0.1:{port}", null, "CRM-v1");
        if (expected == "matched") await QaPublicAddress.VerifyAsync(url, new string('a', 32), CancellationToken.None);
        else
        {
            var error = await Assert.ThrowsAsync<IOException>(() => QaPublicAddress.VerifyAsync(url, new string('a', 32), CancellationToken.None));
            Assert.Contains($"session header: {expected}", error.Message);
        }
        await server;
    }
}
