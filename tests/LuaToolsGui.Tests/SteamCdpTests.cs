using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class SteamCdpTests
{
    [Fact]
    public void AutomaticSelectionSkipsOccupiedPortsAndNeverUses8080()
    {
        var listeners = new List<TcpListener>();
        try
        {
            for (int i = 0; i < 12; i++)
            {
                int port = SteamCdpEndpoint.SelectFreePort();
                Assert.NotEqual(8080, port);
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start(); // all previous selections are still held; a collision fails here
                listeners.Add(listener);
            }
        }
        finally { foreach (var listener in listeners) listener.Stop(); }
    }

    [Theory]
    [InlineData("helper.exe --remote-debugging-port=51234 --other", 51234)]
    [InlineData("helper.exe \"--remote-debugging-port=53210\" --other", 53210)]
    [InlineData("helper.exe --remote-debugging-port 51235", 51235)]
    [InlineData("helper.exe --remote-debugging-port=65536", null)]
    [InlineData("helper.exe --remote-debugging-port=0", null)]
    [InlineData("helper.exe --remote-debugging-port=51234junk", null)]
    [InlineData("helper.exe --other-remote-debugging-port=51234", null)]
    [InlineData("helper.exe --type=renderer", null)]
    public void ReadsTheActualBrowserPort(string command, int? expected) =>
        Assert.Equal(expected, SteamCdpEndpoint.ParsePort(command));

    [Fact]
    public void ListenerOwnershipIsVerifiedInsteadOfTrustingAnotherCdpServer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.True(SteamCdpEndpoint.OwnsListener(Environment.ProcessId, port));
        Assert.False(SteamCdpEndpoint.OwnsListener(-1, port));
        listener.Stop();
        Assert.False(SteamCdpEndpoint.OwnsListener(Environment.ProcessId, port));
        using var process = Process.GetCurrentProcess();
        Assert.False(string.IsNullOrWhiteSpace(SteamCdpEndpoint.ReadCommandLine(process)));
    }

    [Theory]
    [InlineData(8080)]
    [InlineData(null)]
    [InlineData(51234)] // selected port was taken before Steam bound it
    public async Task OldMissingOrConflictingEndpointsMigrateAfterGracePeriod(int? port)
    {
        var now = DateTimeOffset.UtcNow;
        int restarts = 0;
        var connection = new SteamCdpConnection
        {
            FindBrowser = () => new(10, port), OwnsListener = (_, _) => false,
            GamesRunning = () => false, Now = () => now,
            Restart = _ => { restarts++; return Task.CompletedTask; },
        };
        Assert.Null(await connection.GetUrlAsync(default));
        Assert.Equal(0, restarts);
        now += TimeSpan.FromSeconds(11);
        Assert.Null(await connection.GetUrlAsync(default));
        Assert.Equal(1, restarts);
        for (int i = 0; i < 5; i++) await connection.GetUrlAsync(default);
        Assert.Equal(1, restarts); // polling must not cause a restart storm
        for (int i = 0; i < 8; i++)
        {
            now += TimeSpan.FromMinutes(1);
            await connection.GetUrlAsync(default);
        }
        Assert.Equal(3, restarts); // bounded even if CEF never becomes healthy
    }

    [Fact]
    public async Task RunningGameDefersMigrationAndNewBrowserPortIsDiscoveredWithoutRestartingApp()
    {
        var now = DateTimeOffset.UtcNow;
        bool game = true;
        int restarts = 0;
        var browser = new SteamCdpEndpoint.Browser(10, 8080);
        var connection = new SteamCdpConnection
        {
            FindBrowser = () => browser, OwnsListener = (_, port) => port != 8080,
            GamesRunning = () => game, Now = () => now,
            Restart = _ => { restarts++; browser = new(20, 54321); return Task.CompletedTask; },
        };
        await connection.GetUrlAsync(default);
        now += TimeSpan.FromSeconds(15);
        Assert.Null(await connection.GetUrlAsync(default));
        Assert.Equal(0, restarts);
        game = false;
        await connection.GetUrlAsync(default);
        Assert.Equal(1, restarts);
        Assert.Equal("http://127.0.0.1:54321/json", await connection.GetUrlAsync(default));
        browser = new(30, 55432);
        Assert.Equal("http://127.0.0.1:55432/json", await connection.GetUrlAsync(default));
        Assert.Equal(1, restarts);
    }

    [Fact]
    public async Task AbsentBrowserAndCancellationNeverRestartSteam()
    {
        var connection = new SteamCdpConnection { Restart = _ => throw new Exception("Unexpected restart") };
        Assert.Null(await connection.GetUrlAsync(default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.GetUrlAsync(new CancellationToken(true)));
    }

    [Fact]
    public void NormalAndCompatibleLaunchesPassSelectedPortWithoutDisablingSandbox()
    {
        foreach (bool compatibility in new[] { false, true })
        {
            string args = SteamService.StartArguments(compatibility, 54321);
            Assert.Contains("-cef-enable-debugging -devtools-port 54321", args);
            Assert.Contains("steam://open/main", args);
            Assert.DoesNotContain("no-sandbox", args);
            Assert.DoesNotContain("8080", args);
        }
    }
}
