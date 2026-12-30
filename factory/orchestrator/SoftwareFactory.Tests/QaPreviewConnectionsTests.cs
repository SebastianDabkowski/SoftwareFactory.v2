using System.Net;
using System.Net.Sockets;
using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class QaPreviewConnectionsTests
{
    private const int Api = 8080, Database = 5432;
    private const string Listener = "  0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000 1000 0 123 1";
    private const string Client = "  1: 0100007F:AA01 0100007F:1538 01 00000000:00000000 02:00000022 00000000 1000 0 456 1";

    [Fact]
    public void OneProcessMustOwnBothSocketsEvenIfALauncherIsPresent()
    {
        string[] table = [Listener, Client];
        Assert.True(QaPreviewConnections.Matches(table, [[], ["socket:[456]", null, "socket:[123]"]], Api, Database));
        Assert.False(QaPreviewConnections.Matches(table, [["socket:[123]"], ["socket:[456]"]], Api, Database));
        Assert.False(QaPreviewConnections.Matches(table, [["pipe:[123]", "socket:[456]"]], Api, Database));
        Assert.False(QaPreviewConnections.Matches(table, [["socket:[1234]"]], Api, null));
        Assert.True(QaPreviewConnections.Matches(table, [["socket:[123]"]], Api, null));
    }

    [Fact]
    public void AcceptsMappedIpv4ButRequiresExactAddressPortAndState()
    {
        const string mapped = "0000000000000000FFFF00000100007F";
        static bool Match(string listener, string client) => QaPreviewConnections.Matches(
            [listener, client], [["socket:[123]", "socket:[456]"]], Api, Database);

        Assert.True(Match(Listener, Client.Replace("0100007F", mapped)));
        Assert.True(Match(Listener.Replace("0100007F", mapped), Client));
        Assert.False(Match(Listener.Replace("0100007F", "00000000"), Client));
        Assert.False(Match(Listener.Replace("1F90", "1F91"), Client));
        Assert.False(Match(Listener.Replace(" 0A ", " 01 "), Client));
        Assert.False(Match(Listener, Client.Replace("0100007F:1538", "0200007F:1538")));
        Assert.False(Match(Listener, Client.Replace("1538", "1539")));
        Assert.False(Match(Listener, Client.Replace(" 01 ", " 08 ")));
        Assert.False(Match(Listener, Client.Replace("0100007F:AA01 0100007F:1538", "0100007F:1538 0100007F:AA01")));
        Assert.False(Match(Listener, "invalid row"));
    }

    [Fact]
    public void InvalidOrUnavailableProcessAndPortFailClosed()
    {
        Assert.False(QaPreviewConnections.Listens(-1, Api));
        Assert.False(QaPreviewConnections.Listens(int.MaxValue, Api));
        Assert.False(QaPreviewConnections.Listens(Environment.ProcessId, 0));
        Assert.False(QaPreviewConnections.BoundToLease(Environment.ProcessId, Api, Api));
        Assert.False(QaPreviewConnections.BoundToLease(Environment.ProcessId, Api, 65536));
    }

    [Fact]
    public async Task RealLoopbackListenerNeedsAnEstablishedConnectionToTheLease()
    {
        using var api = new TcpListener(IPAddress.Loopback, 0);
        using var lease = new TcpListener(IPAddress.Loopback, 0);
        api.Start();
        lease.Start();
        var apiPort = ((IPEndPoint)api.LocalEndpoint).Port;
        var leasePort = ((IPEndPoint)lease.LocalEndpoint).Port;
        var pid = Environment.ProcessId;
        Assert.Equal(OperatingSystem.IsLinux() && BitConverter.IsLittleEndian, QaPreviewConnections.Listens(pid, apiPort));
        Assert.False(QaPreviewConnections.BoundToLease(pid, apiPort, leasePort));
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian) return;

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, leasePort);
        using var server = await lease.AcceptTcpClientAsync();
        Assert.True(QaPreviewConnections.BoundToLease(pid, apiPort, leasePort));
        api.Stop();
        Assert.False(QaPreviewConnections.BoundToLease(pid, apiPort, leasePort));
    }
}
