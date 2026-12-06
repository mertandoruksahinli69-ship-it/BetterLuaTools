using System.IO;
using System.IO.Compression;
using LuaToolsGui.Models;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class BundledModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-bundled-tests", Guid.NewGuid().ToString("N"));

    private (SettingsService Settings, SteamService Steam, UnlockerService Unlocker) Setup(bool validSteam = true)
    {
        var settings = new SettingsService(Path.Combine(_root, "settings"))
        {
            SteamPathOverride = Path.Combine(_root, "Steam"),
            SelectedMode = "Ost"
        };
        Directory.CreateDirectory(settings.SteamPathOverride);
        if (validSteam) File.WriteAllText(Path.Combine(settings.SteamPathOverride, "steam.exe"), "isolated test fixture");
        var steam = new SteamService(settings);
        var unlocker = new UnlockerService(steam, settings, new CacheService(Path.Combine(_root, "cache")), new GithubProxy());
        return (settings, steam, unlocker);
    }

    [Fact]
    public void LocalModeDefaultsToOpenLuaPackAndPersistsSeparatelyFromNativeMode()
    {
        var (settings, _, _) = Setup();
        Assert.Equal(SettingsService.OpenLuaPack, settings.LocalAddMode);
        settings.LocalAddMode = SettingsService.BetterSteamTools;
        var restored = new SettingsService(Path.Combine(_root, "settings"));
        Assert.Equal(SettingsService.BetterSteamTools, restored.LocalAddMode);
        Assert.Equal("Ost", restored.SelectedMode);
        restored.LocalAddMode = "unsupported";
        Assert.Equal(SettingsService.OpenLuaPack, new SettingsService(Path.Combine(_root, "settings")).LocalAddMode);
    }

    [Fact]
    public async Task BundledReleaseInstallsAllVerifiedFilesAndConfigWithoutChangingLocalMode()
    {
        var (settings, steam, unlocker) = Setup();
        string config = Path.Combine(steam.EffectivePath!, "opensteamtool.toml");
        File.WriteAllText(config, "# preserve\n[cloud]\nenabled = false\n[lua]\npaths = [\"config/lua\"]\n");
        var result = await unlocker.InstallBundledAsync();
        Assert.True(result.Success, result.Error);
        foreach (var (name, hash) in UnlockerService.BundledHashes)
            Assert.Equal(hash, AssetHash.OfFile(Path.Combine(steam.EffectivePath!, name)).ToLowerInvariant());
        Assert.True(unlocker.HasBetterSteamTools);
        Assert.Equal("Bst", new SettingsService(Path.Combine(_root, "settings")).SelectedMode);
        Assert.Equal(SettingsService.OpenLuaPack, settings.LocalAddMode);
        Assert.Contains("config/stplug-in", File.ReadAllText(config));
        Assert.Contains("config/lua", File.ReadAllText(config));
        Assert.Contains("[cloud]\nenabled = false", File.ReadAllText(config).Replace("\r\n", "\n"));
        Assert.Empty(Directory.GetFiles(steam.EffectivePath!, "*.lib"));
        Assert.Empty(Directory.GetFiles(steam.EffectivePath!, "*.exp"));
        Assert.Equal(UnlockerMode.Bst, await unlocker.DetectActiveModeAsync()); // exact local match, no GitHub
    }

    [Fact]
    public async Task BundleIncludesLicenseAndCorrespondingSourceButNoLinkerArtifacts()
    {
        using var stream = typeof(UnlockerService).Assembly.GetManifestResourceStream("LuaToolsGui.Resources.BetterSteamTools-v1.0.4.zip");
        Assert.NotNull(stream);
        using var archive = new ZipArchive(stream);
        Assert.NotNull(archive.GetEntry("LICENSE.txt"));
        Assert.NotNull(archive.GetEntry("BetterSteamTools-v1.0.4-source.zip"));
        Assert.NotNull(archive.GetEntry("SOURCE.txt"));
        Assert.DoesNotContain(archive.Entries, entry => entry.Name.EndsWith(".lib") || entry.Name.EndsWith(".exp"));
        using var source = archive.GetEntry("BetterSteamTools-v1.0.4-source.zip")!.Open();
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        buffer.Position = 0;
        using var code = new ZipArchive(buffer);
        Assert.NotNull(code.GetEntry("BetterSteamTools-1.0.4/LICENSE"));
        Assert.Contains(code.Entries, entry => entry.FullName.StartsWith("BetterSteamTools-1.0.4/src/"));
    }

    [Fact]
    public async Task MissingSteamNeverWritesFilesOrSelectsTheMode()
    {
        var (settings, steam, unlocker) = Setup(validSteam: false);
        Assert.False((await unlocker.InstallBundledAsync()).Success);
        Assert.Equal("Ost", settings.SelectedMode);
        Assert.Empty(Directory.GetFiles(steam.EffectivePath!));
    }

    [Fact]
    public async Task LateConfigWriteFailureRestoresEveryPreviousDllAndMode()
    {
        var (settings, steam, unlocker) = Setup();
        foreach (string name in UnlockerService.BundledHashes.Keys)
            File.WriteAllText(Path.Combine(steam.EffectivePath!, name), "previous-" + name);
        // A directory at the config filename fails after payload copies, exercising rollback.
        Directory.CreateDirectory(Path.Combine(steam.EffectivePath!, "opensteamtool.toml"));
        Assert.False((await unlocker.InstallBundledAsync()).Success);
        foreach (string name in UnlockerService.BundledHashes.Keys)
            Assert.Equal("previous-" + name, File.ReadAllText(Path.Combine(steam.EffectivePath!, name)));
        Assert.Equal("Ost", settings.SelectedMode);
    }

    [Fact]
    public async Task LockedExistingPayloadDoesNotLeaveAPartialInstallation()
    {
        var (settings, steam, unlocker) = Setup();
        string target = Path.Combine(steam.EffectivePath!, "xinput1_4.dll");
        File.WriteAllText(target, "locked original");
        using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False((await unlocker.InstallBundledAsync()).Success);
        Assert.Equal("locked original", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(steam.EffectivePath!, "dwmapi.dll")));
        Assert.Equal("Ost", settings.SelectedMode);
    }

    [Fact]
    public async Task SelectedBstNeedsAnInstalledBackendAndNeverFallsBackToARemoteProvider()
    {
        var (settings, steam, unlocker) = Setup();
        settings.LocalAddMode = SettingsService.BetterSteamTools;
        var local = new LocalPackageService(steam, new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "vault")), settings, unlocker);
        bool imported = false;
        var service = new WalftechService(local)
        {
            RunProvider = (_, _, _) => throw new Exception("No network provider allowed"),
            ImportPackage = (_, _) => { imported = true; return Task.FromResult(true); }
        };
        var result = await service.DownloadLocalAsync(620);
        Assert.False(result.Installed);
        Assert.False(imported);
        Assert.Equal(LuaToolsGui.Resources.Strings.LocalMode_RequiresBst, result.Error);

        Assert.True((await unlocker.InstallBundledAsync()).Success);
        var entry = await local.CreateEntryAsync(620, CancellationToken.None);
        try
        {
            Assert.False(entry.HasDepotData);
            Assert.Contains("addappid(620)", File.ReadAllText(entry.Path));
            Assert.DoesNotContain("setManifestid", File.ReadAllText(entry.Path));
        }
        finally { File.Delete(entry.Path); }
        File.Delete(Path.Combine(steam.EffectivePath!, "OpenSteamTool.dll"));
        Assert.NotNull(local.LocalEntryError);
    }

    [Fact]
    public void SettingsSelectorPersistsTheChoiceAndInstallButtonOnlyRequestsConfirmation()
    {
        var (settings, steam, _) = Setup();
        using var auth = new AuthService(settings, new System.Net.Http.HttpClient(), Path.Combine(_root, "auth.dat"));
        var vm = new LuaToolsGui.ViewModels.SettingsViewModel(settings, auth, steam,
            new HubcapService(new System.Net.Http.HttpClient()));
        Assert.Equal(SettingsService.OpenLuaPack, vm.SelectedLocalAddMode.Tag);
        vm.SelectedLocalAddMode = vm.LocalAddModeOptions.Single(o => o.Tag == SettingsService.BetterSteamTools);
        Assert.Equal(SettingsService.BetterSteamTools, new SettingsService(Path.Combine(_root, "settings")).LocalAddMode);
        bool requested = false;
        vm.RequestInstallBundledMode = () => requested = true;
        vm.InstallBundledModeCommand.Execute(null);
        Assert.True(requested);
        Assert.Equal("Ost", settings.SelectedMode);
        Assert.Empty(Directory.GetFiles(steam.EffectivePath!, "*.dll"));
    }
    [Fact]
    public void LocalModeIsPersistedEvenWhenItIsTheOnlyPreferenceOnANewProfile()
    {
        string profile = Path.Combine(_root, "fresh-profile");
        var settings = new SettingsService(profile);
        settings.LocalAddMode = SettingsService.BetterSteamTools;
        Assert.Equal(SettingsService.BetterSteamTools, new SettingsService(profile).LocalAddMode);
        settings.LocalAddMode = SettingsService.OpenLuaPack;
        Assert.Equal(SettingsService.OpenLuaPack, new SettingsService(profile).LocalAddMode);
    }
    [Fact]
    public async Task OpenLuaPackRequiresACompatibleNativeEngineAndWorksAfterBundledSetup()
    {
        var (settings, steam, unlocker) = Setup();
        var local = new LocalPackageService(steam, new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "vault")), settings, unlocker);
        var flow = new WalftechService(local);
        Assert.Equal(SettingsService.OpenLuaPack, settings.LocalAddMode);
        Assert.True(flow.NeedsLocalEngine);
        Assert.Equal(LuaToolsGui.Resources.Strings.LocalMode_RequiresEngine, local.LocalEntryError);
        Assert.True((await unlocker.InstallBundledAsync()).Success);
        Assert.False(flow.NeedsLocalEngine);
        Assert.Equal(SettingsService.OpenLuaPack, settings.LocalAddMode);
        Assert.Null(local.LocalEntryError);
    }

    [Fact]
    public async Task EngineSetupCancellationDoesNotInstallOrChangeNativeMode()
    {
        var (settings, steam, unlocker) = Setup();
        var vm = new LuaToolsGui.ViewModels.ModeViewModel(unlocker, new ToastService(), steam,
            new CloudRedirectService(new GithubProxy()));
        var pending = vm.PrepareBundledInstallAsync();
        Assert.True(vm.IsConfirming);
        Assert.False(pending.IsCompleted);
        Assert.Same(pending, vm.PrepareBundledInstallAsync());
        vm.CancelConfirmCommand.Execute(null);
        Assert.False(await pending);
        Assert.False(vm.IsConfirming);
        Assert.Equal("Ost", settings.SelectedMode);
        Assert.Empty(Directory.GetFiles(steam.EffectivePath!, "*.dll"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalAddWaitsForEngineSetupAndOnlyContinuesAfterSuccess(bool allow)
    {
        var (settings, _, _) = Setup();
        using var auth = new AuthService(settings, new System.Net.Http.HttpClient(), Path.Combine(_root, "auth.dat"));
        var vm = new LuaToolsGui.ViewModels.DownloadViewModel(null!, null!, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!)
        {
            Details = new GameDetails { AppId = 620, Name = "Test game", Type = "game" }
        };
        var setup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool added = false;
        vm.RequestPrepareLocalEngine = () => setup.Task;
        vm.RequestLocalAdd = id => { Assert.Equal(620, id); added = true; return Task.CompletedTask; };
        var pending = vm.AddLocalCommand.ExecuteAsync(null);
        Assert.True(vm.IsLocalBusy);
        Assert.False(added);
        Assert.False(pending.IsCompleted);
        setup.SetResult(allow);
        await pending;
        Assert.Equal(allow, added);
        Assert.False(vm.IsLocalBusy);
    }
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}