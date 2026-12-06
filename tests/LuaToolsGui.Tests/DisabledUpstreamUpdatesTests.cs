using System.IO;
using System.Text.Json;
using LuaToolsGui.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class DisabledUpstreamUpdatesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-no-updater-tests", Guid.NewGuid().ToString("N"));
    private string SteamRoot => Path.Combine(_root, "Steam");
    private string Frontend => Path.Combine(_root, "plugin");

    private PluginInstallerService CreatePlugin()
    {
        Directory.CreateDirectory(SteamRoot);
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "winmm.dll"), Path.Combine(SteamRoot, "steam.exe"));
        var settings = new SettingsService(Path.Combine(_root, "settings")) { SteamPathOverride = SteamRoot };
        var steam = new SteamService(settings);
        return new PluginInstallerService(steam, new CefInjectorService(steam, NullLogger<CefInjectorService>.Instance),
            frontendDirectory: Frontend);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginStatusUsesPinnedBundledReleaseEvenForForcedChecks(bool force)
    {
        var status = await CreatePlugin().GetStatusAsync(force);
        Assert.Equal("v2.2", status.LatestTag);
        Assert.False(status.Offline); // No internet response is required for the local package.
        Assert.False(status.UpdateAvailable);
        Assert.False(status.DllInstalled);
    }

    [Fact]
    public async Task NormalPluginInstallUsesTheVerifiedEmbeddedPackage()
    {
        var plugin = CreatePlugin();
        var result = await plugin.InstallAsync(null);
        Assert.True(result.ok, result.error);
        Assert.Equal("dc1594774d3003f7c82fbcdaac4cc9bbc81d7ee2ab82dd5f47c4f04cc3bd8236",
            AssetHash.OfFile(Path.Combine(SteamRoot, "winmm.dll")).ToLowerInvariant());
        Assert.True(File.Exists(Path.Combine(Frontend, "public", "luatools.js")));
        var status = await plugin.GetStatusAsync(force: true);
        Assert.True(status.DllMatches);
        Assert.False(status.UpdateAvailable);
    }

    [Fact]
    public async Task LegacyUpdateEndpointAcknowledgesDisabledUpdatesWithoutResolvingAnyServices()
    {
        var services = new RejectServices();
        var server = new HttpServerService(null!, null!, null!, services, NullLogger<HttpServerService>.Instance);
        var (status, body) = await server.HandleCheckUpdates();
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        Assert.False(document.RootElement.GetProperty("updatesEnabled").GetBoolean());
        Assert.Equal(LuaToolsGui.Resources.Strings.Plugin_Feature_AutoUpdate,
            document.RootElement.GetProperty("message").GetString());
        Assert.Equal(0, services.Requests);
    }

    private sealed class RejectServices : IServiceProvider
    {
        public int Requests;
        public object? GetService(Type type) { Requests++; throw new InvalidOperationException("Update endpoint must not start services."); }
    }

    public void Dispose()
    {
        PluginInstallerService.RemoveCdpMarkerJunction(Path.Combine(SteamRoot, ".cef-enable-remote-debugging"));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
