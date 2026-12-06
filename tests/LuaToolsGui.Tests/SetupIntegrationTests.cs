using System.IO;
using System.IO.Compression;
using LuaToolsGui.Models;
using LuaToolsGui.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class SetupIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-setup-tests", Guid.NewGuid().ToString("N"));
    private string SteamRoot => Path.Combine(_root, "Steam");
    private string Frontend => Path.Combine(_root, "plugin");
    private SteamStartupService _startup = null!;

    private (SettingsService Settings, SteamService Steam, UnlockerService Engine,
        PluginInstallerService Plugin, SetupIntegrationService Setup) Create(bool steamInstalled = true)
    {
        Directory.CreateDirectory(SteamRoot);
        if (steamInstalled) File.Copy(Environment.ProcessPath!, Path.Combine(SteamRoot, "steam.exe"));
        var settings = new SettingsService(Path.Combine(_root, "settings")) { SteamPathOverride = SteamRoot };
        var cache = new CacheService(Path.Combine(_root, "cache"));
        var steam = new SteamService(settings);
        var proxy = new GithubProxy();
        var engine = new UnlockerService(steam, settings, cache, proxy);
        var startup = new SteamStartupService(steam, settings);
        _startup = startup;
        var plugin = new PluginInstallerService(steam,
            new CefInjectorService(steam, NullLogger<CefInjectorService>.Instance), startup, Frontend);
        return (settings, steam, engine, plugin, new SetupIntegrationService(steam, settings, cache, engine, plugin, startup));
    }

    [Fact]
    public async Task UpgradePreservesCustomModeAndDoesNotReinstallRemovedIntegrations()
    {
        var (settings, _, _, _, setup) = Create();
        settings.SelectedMode = "Custom";
        settings.GuestName = "Upgrade fixture";
        File.WriteAllText(Path.Combine(SteamRoot, "OpenSteamTool.dll"), "user managed engine");
        var result = await setup.InstallAsync(verifyStartup: false, updateExisting: true);
        Assert.Equal(0, result.Code);
        Assert.Equal("Custom", settings.SelectedMode);
        Assert.Equal("Upgrade fixture", settings.GuestName);
        Assert.Equal("user managed engine", File.ReadAllText(Path.Combine(SteamRoot, "OpenSteamTool.dll")));
        Assert.False(File.Exists(Path.Combine(SteamRoot, "winmm.dll")));
        Assert.False(Directory.Exists(Frontend));
    }

    [Fact]
    public async Task UpgradeKeepsBetterSteamToolsChannelAndPluginRemovalChoice()
    {
        var (settings, _, engine, _, setup) = Create();
        Assert.True((await engine.InstallBundledAsync()).Success);
        Assert.Equal("Bst", settings.SelectedMode);
        var result = await setup.InstallAsync(verifyStartup: false, updateExisting: true);
        Assert.Equal(0, result.Code);
        Assert.Equal("Bst", settings.SelectedMode);
        Assert.Equal(UnlockerService.BundledHashes["OpenSteamTool.dll"],
            AssetHash.OfFile(Path.Combine(SteamRoot, "OpenSteamTool.dll")).ToLowerInvariant());
        Assert.False(File.Exists(Path.Combine(SteamRoot, "winmm.dll")));
    }

    [Fact]
    public async Task PluginUpgradePreservesCustomEngineAndClearsLegacy8080Marker()
    {
        var (settings, _, _, plugin, setup) = Create();
        Assert.True((await plugin.InstallBundledAsync()).ok);
        settings.SelectedMode = "Custom";
        File.WriteAllText(Path.Combine(SteamRoot, "OpenSteamTool.dll"), "custom engine");
        string marker = Path.Combine(SteamRoot, ".cef-enable-remote-debugging");
        File.WriteAllText(marker, "legacy marker");
        Assert.Equal(0, (await setup.InstallAsync(verifyStartup: false, updateExisting: true)).Code);
        Assert.Equal("Custom", settings.SelectedMode);
        Assert.Equal("custom engine", File.ReadAllText(Path.Combine(SteamRoot, "OpenSteamTool.dll")));
        Assert.True((await plugin.GetStatusAsync()).DllMatches);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task OfflineSetupInstallsBothVerifiedComponentsAndPreservesGameFiles()
    {
        var (settings, steam, engine, plugin, setup) = Create();
        Directory.CreateDirectory(steam.StPlugInDir!);
        string lua = Path.Combine(steam.StPlugInDir!, "620.lua");
        File.WriteAllText(lua, "addappid(620)");
        var result = await setup.InstallAsync(verifyStartup: false);
        Assert.Equal(0, result.Code);
        foreach (var (name, hash) in UnlockerService.OpenSteamToolHashes)
            Assert.Equal(hash, AssetHash.OfFile(Path.Combine(SteamRoot, name)).ToLowerInvariant());
        Assert.Equal("Ost", settings.SelectedMode);
        Assert.Equal(UnlockerMode.Ost, await engine.DetectActiveModeAsync());
        Assert.Contains("config/stplug-in", File.ReadAllText(Path.Combine(SteamRoot, "opensteamtool.toml")));
        Assert.Equal("dc1594774d3003f7c82fbcdaac4cc9bbc81d7ee2ab82dd5f47c4f04cc3bd8236",
            AssetHash.OfFile(Path.Combine(SteamRoot, "winmm.dll")).ToLowerInvariant());
        Assert.Equal(AssetHash.OfFile(PluginInstallerService.SystemLibraryFor(Path.Combine(SteamRoot, "steam.exe"), "winmm.dll")),
            AssetHash.OfFile(Path.Combine(SteamRoot, "winmm_real.dll")));
        Assert.True(File.Exists(Path.Combine(Frontend, "public", "luatools.js")));
        Assert.Equal("addappid(620)", File.ReadAllText(lua));
        Assert.Empty(Directory.GetFiles(SteamRoot, "*.lib"));
        Assert.Empty(Directory.GetFiles(SteamRoot, "*.exp"));
        Assert.True(plugin.IsInstalledLocally());
    }

    [Fact]
    public async Task PluginRemovalKeepsNativeEngineAndLuaAndRemovesTheDanglingDebugMarker()
    {
        var (_, steam, _, plugin, setup) = Create();
        Assert.Equal(0, (await setup.InstallAsync(verifyStartup: false)).Code);
        Directory.CreateDirectory(steam.StPlugInDir!);
        string lua = Path.Combine(steam.StPlugInDir!, "620.lua");
        File.WriteAllText(lua, "keep game");
        var result = await plugin.UninstallAsync();
        Assert.True(result.ok, result.error);
        Assert.False(File.Exists(Path.Combine(SteamRoot, "winmm.dll")));
        Assert.False(File.Exists(Path.Combine(SteamRoot, "winmm_real.dll")));
        Assert.False(Directory.Exists(Frontend));
        Assert.True(File.Exists(Path.Combine(SteamRoot, "OpenSteamTool.dll")));
        Assert.Equal("keep game", File.ReadAllText(lua));
        Assert.ThrowsAny<IOException>(() => File.GetAttributes(Path.Combine(SteamRoot, ".cef-enable-remote-debugging")));
    }

    [Fact]
    public async Task FailedPluginStageRestoresPriorNativeFilesAndMode()
    {
        var (settings, _, _, _, setup) = Create();
        settings.SelectedMode = "Custom";
        foreach (string name in UnlockerService.OpenSteamToolHashes.Keys)
            File.WriteAllText(Path.Combine(SteamRoot, name), "previous " + name);
        File.WriteAllText(Path.Combine(SteamRoot, "opensteamtool.toml"), "# existing config\n");
        File.WriteAllText(Frontend, "blocked frontend destination");
        Assert.Equal(2, (await setup.InstallAsync(verifyStartup: false)).Code);
        foreach (string name in UnlockerService.OpenSteamToolHashes.Keys)
            Assert.Equal("previous " + name, File.ReadAllText(Path.Combine(SteamRoot, name)));
        Assert.Equal("Custom", settings.SelectedMode);
        Assert.Equal("# existing config\n", File.ReadAllText(Path.Combine(SteamRoot, "opensteamtool.toml")));
        Assert.False(File.Exists(Path.Combine(SteamRoot, "winmm.dll")));
        Assert.Equal("blocked frontend destination", File.ReadAllText(Frontend));
    }

    [Fact]
    public async Task MissingSteamReportsSkippedInsteadOfClaimingIntegrationSuccess()
    {
        var (_, _, _, _, setup) = Create(steamInstalled: false);
        Assert.Equal(20, (await setup.InstallAsync(verifyStartup: false)).Code);
        Assert.Empty(Directory.GetFiles(SteamRoot));
    }

    [Fact]
    public async Task FailedUpstreamStartupUsesAndVerifiesTheCompatibleBundle()
    {
        var (settings, _, _, _, setup) = Create();
        int launches = 0;
        _startup.Timeout = TimeSpan.FromMilliseconds(30);
        _startup.StableFor = TimeSpan.FromMilliseconds(3);
        _startup.PollInterval = TimeSpan.FromMilliseconds(1);
        _startup.Launch = () => { launches++; return true; };
        _startup.Probe = () => settings.SelectedMode == "Bst" ? new(true, true, true) : default;
        var result = await setup.InstallAsync();
        Assert.Equal(0, result.Code);
        Assert.Contains("BetterSteamTools", result.Message);
        Assert.Equal("Bst", settings.SelectedMode);
        Assert.Equal(2, launches);
        foreach (var (name, hash) in UnlockerService.BundledHashes)
            Assert.Equal(hash, AssetHash.OfFile(Path.Combine(SteamRoot, name)).ToLowerInvariant());
    }

    [Fact]
    public async Task FailedFallbackRestoresThePreviousNativeInstallation()
    {
        var (settings, _, _, _, setup) = Create();
        settings.SelectedMode = "Custom";
        File.WriteAllText(Path.Combine(SteamRoot, "OpenSteamTool.dll"), "previous engine");
        _startup.Timeout = TimeSpan.FromMilliseconds(20);
        _startup.PollInterval = TimeSpan.FromMilliseconds(1);
        _startup.Launch = () => true;
        _startup.Probe = () => default;
        var result = await setup.InstallAsync();
        Assert.Equal(3, result.Code);
        Assert.Equal("Custom", settings.SelectedMode);
        Assert.Equal("previous engine", File.ReadAllText(Path.Combine(SteamRoot, "OpenSteamTool.dll")));
        Assert.False(File.Exists(Path.Combine(SteamRoot, "xinput1_4.dll")));
        Assert.False(File.Exists(Path.Combine(SteamRoot, "winmm.dll")));
    }

    [Fact]
    public void KnownNativeCrashIsRestrictedToTheExactSteamClientBuild()
    {
        Assert.True(UnlockerService.IsUpstreamBundleIncompatible("253E0A11A4415B38C78A42F7BDD6ECC426455F06C1BA6453A48090DF3142DBBC"));
        Assert.False(UnlockerService.IsUpstreamBundleIncompatible(new string('0', 64)));
    }

    [Fact]
    public void OfficialStablePackageIncludesItsLicenseAndCorrespondingSource()
    {
        using var stream = typeof(UnlockerService).Assembly.GetManifestResourceStream("LuaToolsGui.Resources.OpenSteamTool-1.4.8.zip");
        Assert.NotNull(stream);
        using var archive = new ZipArchive(stream);
        Assert.NotNull(archive.GetEntry("LICENSE.txt"));
        Assert.NotNull(archive.GetEntry("OpenSteamTool-1.4.8-source.zip"));
        Assert.DoesNotContain(archive.Entries, e => e.Name.EndsWith(".lib") || e.Name.EndsWith(".exp"));
    }

    public void Dispose()
    {
        PluginInstallerService.RemoveCdpMarkerJunction(Path.Combine(SteamRoot, ".cef-enable-remote-debugging"));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
