using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class ProviderDnsProxyTests
{
    [Theory]
    [InlineData("CONNECT walftech.com:443 HTTP/1.1", "walftech.com")]
    [InlineData("CONNECT cdn.walftech.com:443 HTTP/1.0", "cdn.walftech.com")]
    [InlineData("CONNECT walftech.com:80 HTTP/1.1", null)]
    [InlineData("CONNECT 127.0.0.1:443 HTTP/1.1", null)]
    [InlineData("CONNECT localhost:443 HTTP/1.1", null)]
    [InlineData("CONNECT computer.local:443 HTTP/1.1", null)]
    [InlineData("CONNECT user@walftech.com:443 HTTP/1.1", null)]
    [InlineData("GET https://walftech.com/ HTTP/1.1", null)]
    public void OnlyPublicHttpsAuthoritiesAreTunneled(string line, string? expected) =>
        Assert.Equal(expected, ProviderDnsProxy.TargetHost(line));

    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.1.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    public void PrivateDnsAnswersCannotReachLocalServices(string address, bool expected) =>
        Assert.Equal(expected, ProviderDnsProxy.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrPrivateDnsAnswersFailWithoutSystemDnsFallback(bool privateAnswer)
    {
        string? resolved = null;
        using var proxy = new ProviderDnsProxy((host, _) =>
        {
            resolved = host;
            return Task.FromResult(privateAnswer ? new[] { IPAddress.Loopback } : Array.Empty<IPAddress>());
        }, (_, _) => throw new Exception("Must not connect"));
        using var client = new TcpClient();
        await client.ConnectAsync(new Uri(proxy.Address).Host, new Uri(proxy.Address).Port);
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT browser.test:443 HTTP/1.1\r\nHost: browser.test\r\n\r\n"));
        using var reader = new StreamReader(stream);
        Assert.Equal("HTTP/1.1 502 Bad Gateway", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("browser.test", resolved);
    }

    [Fact]
    public async Task IndependentTunnelsResolveHostsAndRelayOpaqueBytesWithoutMixingDownloads()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var hosts = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var proxy = new ProviderDnsProxy((host, _) =>
        {
            hosts.Add(host);
            return Task.FromResult(new[] { IPAddress.Parse("1.1.1.1") });
        }, async (addresses, ct) =>
        {
            Assert.Equal(IPAddress.Parse("1.1.1.1"), Assert.Single(addresses));
            var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, port, ct);
            return socket.GetStream();
        });
        async Task Serve()
        {
            using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = connection.GetStream();
            byte[] bytes = new byte[8192];
            await stream.ReadExactlyAsync(bytes, deadline.Token);
            Array.Reverse(bytes);
            await stream.WriteAsync(bytes, deadline.Token);
        }
        Task servers = Task.WhenAll(Serve(), Serve());
        async Task Transfer(int seed)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, new Uri(proxy.Address).Port, deadline.Token);
            using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT browser.test:443 HTTP/1.1\r\nHost: browser.test\r\n\r\n"), deadline.Token);
            byte[] expectedHeader = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
            byte[] header = new byte[expectedHeader.Length];
            await stream.ReadExactlyAsync(header, deadline.Token);
            Assert.Equal(expectedHeader, header);
            byte[] bytes = new byte[8192];
            new Random(seed).NextBytes(bytes);
            await stream.WriteAsync(bytes, deadline.Token);
            byte[] received = new byte[bytes.Length];
            await stream.ReadExactlyAsync(received, deadline.Token);
            Array.Reverse(bytes);
            Assert.Equal(bytes, received);
        }
        await Task.WhenAll(Transfer(1), Transfer(2));
        await servers;
        Assert.Equal(2, hosts.Count);
        Assert.All(hosts, host => Assert.Equal("browser.test", host));
    }
}
