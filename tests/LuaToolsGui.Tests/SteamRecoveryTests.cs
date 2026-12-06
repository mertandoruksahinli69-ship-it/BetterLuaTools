using System.IO;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;
using LuaToolsGui.Views;
using Xunit;
using Strings = LuaToolsGui.Resources.Strings;
using Result = LuaToolsGui.Services.WalftechService.Result;
using Source = LuaToolsGui.Services.WalftechService.Source;

namespace LuaToolsGui.Tests;

public class SteamRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-recovery-tests", Guid.NewGuid().ToString("N"));
    private readonly SettingsService _settings;
    private readonly SteamService _steam;
    private readonly CacheService _cache;
    private readonly string _logs;
    public SteamRecoveryTests()
    {
        _settings = new SettingsService(Path.Combine(_root, "settings")) { SteamPathOverride = Path.Combine(_root, "Steam") };
        _steam = new SteamService(_settings);
        _cache = new CacheService(Path.Combine(_root, "cache"));
        _logs = Path.Combine(_steam.EffectivePath!, "logs");
        Directory.CreateDirectory(_logs);
        File.WriteAllText(Path.Combine(_steam.EffectivePath!, "steam.exe"), "fake - never executed");
        foreach (int id in new[] { 4001890, 730 })
        {
            string apps = Path.Combine(_steam.EffectivePath!, "steamapps");
            Directory.CreateDirectory(Path.Combine(apps, "common", id.ToString()));
            File.WriteAllText(Path.Combine(apps, $"appmanifest_{id}.acf"), $"\"AppState\"\n{{\n\"appid\" \"{id}\"\n\"installdir\" \"{id}\"\n}}");
        }
    }
    private GameRepairService Game() => new(_steam, new SteamLibraryService(_steam), _settings, _cache);
    private SteamStartupService Startup() => new(_steam, _settings)
    {
        Timeout = TimeSpan.FromMilliseconds(150), StableFor = TimeSpan.FromMilliseconds(10),
        PollInterval = TimeSpan.FromMilliseconds(5), Stop = () => Task.CompletedTask
    };
    private static string FailureLine(long id = 4001890, int code = 51) =>
        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] AppID {id} no longer tracking PID 512, exit code {code}";
    private static GameRepairService.Failure Failure(long id = 4001890) => GameRepairService.ParseFailure(FailureLine(id))!;
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public async Task ProcessCreationWithoutWindowDoesNotCountAsHealthyAndRetriesOnce()
    {
        var service = Startup();
        int regular = 0, compatible = 0, stops = 0;
        service.Launch = () => { regular++; return true; };
        service.LaunchCompatible = () => { compatible++; return true; };
        service.Stop = () => { stops++; return Task.CompletedTask; };
        service.Probe = () => new(true, true, false);
        var result = await service.StartAsync();
        Assert.False(result.Started);
        Assert.Equal(1, regular);
        Assert.Equal(1, compatible);
        Assert.Equal(1, stops);
        Assert.False(_settings.SteamCompatibilityMode);
    }

    [Fact]
    public async Task CompatibilityRetryKeepsLuaManifestsAndDllsAndPersistsOnlyAfterReady()
    {
        var service = Startup();
        bool compatible = false;
        Directory.CreateDirectory(_steam.StPlugInDir!);
        Directory.CreateDirectory(_steam.DepotCacheDir!);
        string[] files = [Path.Combine(_steam.StPlugInDir!, "4001890.lua"),
            Path.Combine(_steam.DepotCacheDir!, "1_2.manifest"), Path.Combine(_steam.EffectivePath!, "dwmapi.dll")];
        foreach (string path in files) File.WriteAllText(path, "preserve");
        service.Launch = () => true;
        service.LaunchCompatible = () => { compatible = true; return true; };
        service.Probe = () => new(true, true, compatible);
        var result = await service.StartAsync();
        Assert.True(result.Started);
        Assert.True(result.CompatibilityUsed);
        Assert.True(new SettingsService(Path.Combine(_root, "settings")).SteamCompatibilityMode);
        foreach (string path in files) Assert.Equal("preserve", File.ReadAllText(path));
    }

    [Fact]
    public async Task BootstrapUpdateWithoutCefIsNotInterrupted()
    {
        var service = Startup();
        service.Launch = () => true;
        service.LaunchCompatible = () => throw new Exception("must not retry");
        service.Stop = () => throw new Exception("must not stop updating Steam");
        service.Probe = () => new(true, false, false);
        Assert.Equal(Strings.Steam_StillStarting, (await service.StartAsync()).Error);
    }

    [Fact]
    public async Task AutoRecoveryDisabledDoesNotRetry()
    {
        _settings.AutoSteamRecovery = false;
        var service = Startup();
        service.Launch = () => true;
        service.LaunchCompatible = () => throw new Exception("must not retry");
        service.Probe = () => default;
        Assert.False((await service.StartAsync()).Started);
    }

    [Fact]
    public async Task ConcurrentRequestsShareOneSteamLaunch()
    {
        var service = Startup();
        int launches = 0;
        service.Launch = () => { Interlocked.Increment(ref launches); return true; };
        service.Probe = () => new(true, true, true);
        var a = service.StartAsync();
        var b = service.StartAsync(restart: true);
        Assert.True((await a).Started);
        Assert.True((await b).Started);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(3010)]
    [InlineData(28)]
    public void NormalOrUnrecognizedExitDoesNotTriggerRepair(int code) =>
        Assert.Null(GameRepairService.ParseFailure(FailureLine(code: code)));

    [Fact]
    public async Task OwnershipDenialNeverRequestsValidationOrClaimsRepair()
    {
        File.WriteAllText(Path.Combine(_logs, "content_log.txt"),
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] AppID 4001890 failed to update ownership ticket (Access Denied)\n");
        var service = Game();
        service.RequestValidation = _ => throw new Exception("must not fake a ticket or loop validation");
        Assert.Equal(string.Format(Strings.Repair_OwnershipDenied, 4001890), await service.RepairAsync(Failure()));
        Assert.Null(_cache.GameRepairAttemptAt(4001890));
    }

    [Fact]
    public void UnrelatedOrOldOwnershipDenialIsNotMisattributed()
    {
        Assert.False(GameRepairService.HasOwnershipDenial(
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] AppID 730 failed to update ownership ticket (Access Denied)", Failure()));
        Assert.False(GameRepairService.HasOwnershipDenial(
            $"[{DateTime.Now.AddHours(-1):yyyy-MM-dd HH:mm:ss}] AppID 4001890 failed to update ownership ticket (Access Denied)", Failure()));
    }

    [Fact]
    public async Task ValidationIsSerialAndRequiresFreshValidationMarkersBeforeCompletion()
    {
        var service = Game();
        int requests = 0;
        service.RequestValidation = _ => { requests++; return true; };
        Assert.Equal(string.Format(Strings.Repair_Requested, 4001890), await service.RepairAsync(Failure()));
        await service.ObserveContentAsync(["[t] AppID 4001890 state changed : Fully Installed,"]);
        Assert.Equal(Strings.Repair_AlreadyPending, await service.RepairAsync(Failure(730)));
        await service.ObserveContentAsync(["[t] AppID 4001890 App update changed : Running Update,Validating,",
            "[t] AppID 4001890 state changed : Fully Installed,"]);
        Assert.Equal(string.Format(Strings.Repair_ValidationCompleted, 4001890), service.Status);
        Assert.Equal(string.Format(Strings.Repair_StillFailing, 4001890), await service.RepairAsync(Failure()));
        Assert.Equal(1, requests);
        Assert.NotNull(new CacheService(Path.Combine(_root, "cache")).GameRepairAttemptAt(4001890));
    }

    [Fact]
    public async Task FailedRequestIsNotPersistedAsRepairAndCanBeRetried()
    {
        var service = Game();
        service.RequestValidation = _ => false;
        Assert.Equal(Strings.Repair_RequestFailed, await service.RepairAsync(Failure()));
        Assert.Null(_cache.GameRepairAttemptAt(4001890));
        service.RequestValidation = _ => true;
        Assert.Equal(string.Format(Strings.Repair_Requested, 4001890), await service.RepairAsync(Failure()));
    }

    [Fact]
    public async Task RunningGameAndMissingInstallAreNeverValidated()
    {
        var service = Game();
        service.RequestValidation = _ => throw new Exception("must not validate");
        Assert.Equal(Strings.Repair_NotInstalled, await service.RepairAsync(Failure(999999)));
        File.WriteAllText(Path.Combine(_logs, "content_log.txt"), "[t] AppID 4001890 state changed : Fully Installed,App Running,\n");
        Assert.Equal(Strings.Repair_GameRunning, await service.RepairAsync(Failure()));
    }

    [Fact]
    public void LogCursorStartsAtEofBuffersPartialLinesAndHandlesTruncation()
    {
        string path = Path.Combine(_logs, "fixture.txt");
        File.WriteAllText(path, "old historical failure\n");
        var cursor = new GameRepairService.LogCursor();
        Assert.Empty(GameRepairService.ReadNewLines(path, cursor));
        File.AppendAllText(path, "new part");
        Assert.Empty(GameRepairService.ReadNewLines(path, cursor));
        File.AppendAllText(path, " two\n");
        Assert.Equal(new[] { "new part two" }, GameRepairService.ReadNewLines(path, cursor));
        File.WriteAllText(path, "reset\n");
        Assert.Equal(new[] { "reset" }, GameRepairService.ReadNewLines(path, cursor));
    }

    [Fact]
    public async Task MissingExecutableConsoleErrorIsDiagnosedWithoutPretendingToDownloadFix()
    {
        var service = Game();
        service.RequestValidation = _ => throw new Exception("wrong repair");
        File.WriteAllText(Path.Combine(_logs, "gameprocess_log.txt"), FailureLine() + "\n");
        File.WriteAllText(Path.Combine(_logs, "console_log.txt"),
            $"[{DateTime.Now.AddSeconds(1):yyyy-MM-dd HH:mm:ss}] GameAction [AppID 4001890, ActionID 1] : LaunchApp failed with AppError_28 with \"bad quoted path\"\n");
        Assert.Equal(string.Format(Strings.Repair_MissingExecutable, 4001890), await service.RepairLastFailureAsync());
    }

    [Fact]
    public void QuotedAbsoluteExecutableIsConvertedOnlyInsideInstallDirectory()
    {
        string root = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(root, "How to Fish"));
        string path = Path.Combine(root, "How to Fish", "How to Fish.exe");
        File.WriteAllText(path, "fixture");
        Assert.True(LaunchOptionsViewModel.TryNormalizeExecutable('"' + path + '"', root, out string relative));
        Assert.Equal(Path.Combine("How to Fish", "How to Fish.exe"), relative);
        Assert.False(LaunchOptionsViewModel.TryNormalizeExecutable('"' + path + '"', root + "-other", out _));
        Assert.False(LaunchOptionsViewModel.TryNormalizeExecutable(path + " -windowed", root, out _));
        Assert.False(LaunchOptionsViewModel.TryNormalizeExecutable(@"..\outside.exe", root, out _));
    }

    [Fact]
    public void RecoverySettingsAndCooldownAreSavedEvenWhenTheyAreTheOnlyFields()
    {
        string dir = Path.Combine(_root, "only");
        var settings = new SettingsService(dir) { AutoSteamRecovery = false, SteamCompatibilityMode = true, AutoGameRepair = false };
        var loaded = new SettingsService(dir);
        Assert.False(loaded.AutoSteamRecovery);
        Assert.True(loaded.SteamCompatibilityMode);
        Assert.False(loaded.AutoGameRepair);
        Parallel.For(0, 50, i => { settings.GuestName = "Local" + i; settings.AutoGameRepair = i % 2 == 0; });
        Assert.StartsWith("Local", new SettingsService(dir).GuestName);
        Assert.Contains("-cef-disable-gpu", SteamService.StartArguments(true));
        Assert.DoesNotContain("-cef-disable-gpu", SteamService.StartArguments(false));
        Assert.DoesNotContain("no-sandbox", SteamService.StartArguments(true));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(4, false)]
    public async Task PluginCanFallbackOnProviderConnectivityButDesktopRemainsSingleSource(int code, bool plugin)
    {
        var seen = new List<Source>();
        var service = new WalftechService { RunSource = (source, _, _, _) =>
        {
            seen.Add(source);
            return Task.FromResult(source == Source.Walftech ? (Result)code : Result.Installed);
        }};
        Assert.Equal(plugin, (await service.DownloadAsync(730, useFallbacks: plugin)).Installed);
        Assert.Equal(plugin ? new[] { Source.Walftech, Source.OpenLua } : new[] { Source.Walftech }, seen);
    }

    [Theory]
    [InlineData(500, 5)]
    [InlineData(504, 5)]
    [InlineData(403, 0)]
    [InlineData(404, 1)]
    [InlineData(410, 1)]
    [InlineData(429, 0)]
    public void ProviderHttpErrorsKeepAuthorizationSeparateFromConnectivity(int status, int expected) =>
        Assert.Equal((Result)expected, WalftechDownloadWindow.HttpFailure(status));

    [Fact]
    public void GeneratorResponseClassificationUsesExactHttpsEndpoint()
    {
        Assert.True(WalftechDownloadWindow.IsGeneratorRequest("https://walftech.com/gen_download.php?app=730"));
        Assert.False(WalftechDownloadWindow.IsGeneratorRequest("https://walftech.com.evil/gen_download.php"));
        Assert.False(WalftechDownloadWindow.IsGeneratorRequest("https://ads.walftech.com/gen_download.php"));
        Assert.False(WalftechDownloadWindow.IsGeneratorRequest("http://walftech.com/gen_download.php"));
    }
}
