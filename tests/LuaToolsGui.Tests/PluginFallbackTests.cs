using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using LuaToolsGui.Services;
using LuaToolsGui.Services.AppInfo;
using LuaToolsGui.Views;
using Xunit;
using Source = LuaToolsGui.Services.WalftechService.Source;
using Result = LuaToolsGui.Services.WalftechService.Result;

namespace LuaToolsGui.Tests;

public class PluginFallbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-fallback-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PluginTriesSourcesInOrderAndStopsAfterSuccess(int successAt)
    {
        var seen = new List<Source>();
        var service = new WalftechService { RunSource = (source, id, report, _) =>
        {
            Assert.Equal(5251110, id);
            seen.Add(source);
            report("source-status");
            return Task.FromResult((int)source == successAt ? Result.Installed : Result.Unavailable);
        }};
        var state = await service.DownloadAsync(5251110, useFallbacks: true);
        Assert.True(state.Installed);
        Assert.Null(state.Error);
        Assert.Equal(Enumerable.Range(0, successAt + 1).Select(i => (Source)i), seen);
    }

    [Fact]
    public async Task DesktopDoesNotUsePluginFallbacks()
    {
        var seen = new List<Source>();
        var service = new WalftechService { RunSource = (source, _, _, _) =>
        { seen.Add(source); return Task.FromResult(Result.Unavailable); }};
        Assert.False((await service.DownloadAsync(620)).Installed);
        Assert.Equal(new[] { Source.Walftech }, seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnsupportedPackageUsesAnIndependentSourceOnlyForPluginRequests(bool useFallbacks)
    {
        var seen = new List<Source>();
        var service = new WalftechService { RunSource = (source, _, _, _) =>
        {
            seen.Add(source);
            return Task.FromResult(source == Source.Walftech ? Result.UnsupportedPackage : Result.Installed);
        }};
        var state = await service.DownloadAsync(1763050, useFallbacks: useFallbacks);
        Assert.Equal(useFallbacks, state.Installed);
        Assert.Equal(useFallbacks ? new[] { Source.Walftech, Source.OpenLua } : new[] { Source.Walftech }, seen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task WalftechFailureOrCancellationDoesNotStartAlternateServices(int result)
    {
        int calls = 0;
        var service = new WalftechService { RunSource = (_, _, _, _) =>
        { calls++; return Task.FromResult((Result)result); }};
        Assert.False((await service.DownloadAsync(620, useFallbacks: true)).Installed);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OpenLuaFailureTriesRemluaButDeclinedImportStopsTheChain()
    {
        var seen = new List<Source>();
        var service = new WalftechService { RunSource = (source, _, _, _) =>
        {
            seen.Add(source);
            return Task.FromResult(source switch {
                Source.Walftech => Result.Unavailable,
                Source.OpenLua => Result.Failed,
                _ => Result.Cancelled
            });
        }};
        Assert.False((await service.DownloadAsync(620, useFallbacks: true)).Installed);
        Assert.Equal(new[] { Source.Walftech, Source.OpenLua, Source.Remlua }, seen);
    }

    [Fact]
    public async Task MissingAllSourcesIsAnErrorAndNeverPretendsToGenerateAManifest()
    {
        var service = new WalftechService { RunSource = (_, _, _, _) => Task.FromResult(Result.Unavailable) };
        var state = await service.DownloadAsync(620, useFallbacks: true);
        Assert.False(state.Installed);
        Assert.False(state.Busy);
        Assert.Equal(LuaToolsGui.Resources.Strings.Plugin_NoPackage, state.Error);
    }

    [Fact]
    public async Task PluginJoiningAnExistingDesktopRequestEnablesTheChainWithoutDuplicateDownloads()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<Source>();
        var service = new WalftechService { RunSource = (source, _, _, _) =>
        {
            seen.Add(source);
            if (source != Source.Walftech) return Task.FromResult(Result.Installed);
            entered.SetResult();
            return release.Task;
        }};
        var desktop = service.DownloadAsync(620);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(desktop, service.DownloadAsync(620, useFallbacks: true));
        release.SetResult(Result.Unavailable);
        Assert.True((await desktop).Installed);
        Assert.Equal(new[] { Source.Walftech, Source.OpenLua }, seen);
    }

    [Theory]
    [InlineData("https://openlua.cloud/?app=620", 1, true)]
    [InlineData("blob:https://openlua.cloud/file", 1, true)]
    [InlineData("blob:https://openlua.cloud.evil.invalid/file", 1, false)]
    [InlineData("https://openlua.cloud.evil.invalid/", 1, false)]
    [InlineData("https://remlua.com/", 2, true)]
    [InlineData("https://short.walftech.com/a", 2, true)]
    [InlineData("https://short.walftech.com/a", 1, false)]
    [InlineData("https://evil.invalid/", 2, false)]
    [InlineData("file:///C:/Windows/win.ini", 2, false)]
    [InlineData("steam://run/620", 2, false)]
    public void ProviderNavigationIsConfinedToItsOwnFlow(string uri, int source, bool allowed) =>
        Assert.Equal(allowed, WalftechDownloadWindow.IsSourceNavigation(uri, (Source)source));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalCreationRequiresExistingDepotKeysAndActualMatchingManifest(bool hasKey, bool hasManifest)
    {
        var settings = new SettingsService(Path.Combine(_root, "settings")) { SteamPathOverride = Path.Combine(_root, "Steam") };
        var steam = new SteamService(settings);
        var vault = new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "vault"));
        Directory.CreateDirectory(steam.StPlugInDir!);
        string key = new('a', 64);
        File.WriteAllText(Path.Combine(steam.StPlugInDir!, "620.lua"), "addappid(620)\n" +
            (hasKey ? $"addappid(621, 1, \"{key}\")\nsetManifestid(621, \"123\", 0)\n" : ""));
        byte[] metadata = { 0x08, 0xED, 0x04, 0x10, 0x7B }; // depot 621, gid 123
        byte[] original = new byte[8 + metadata.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(original, 0x1F4812BE);
        BinaryPrimitives.WriteUInt32LittleEndian(original.AsSpan(4), (uint)metadata.Length);
        metadata.CopyTo(original, 8);
        if (hasManifest) {
            Directory.CreateDirectory(steam.DepotCacheDir!);
            File.WriteAllBytes(Path.Combine(steam.DepotCacheDir!, "621_123.manifest"), original);
        }
        string? zip = await new LocalPackageService(steam, vault).CreateAsync(620, CancellationToken.None);
        if (!hasKey || !hasManifest) { Assert.Null(zip); return; }
        Assert.NotNull(zip);
        try {
            using var archive = ZipFile.OpenRead(zip);
            using var reader = new StreamReader(archive.GetEntry("620.lua")!.Open());
            Assert.Contains($"addappid(621, 1, \"{key}\")", await reader.ReadToEndAsync());
            using var memory = new MemoryStream();
            using var manifest = archive.GetEntry("621_123.manifest")!.Open();
            await manifest.CopyToAsync(memory);
            Assert.Equal(original, memory.ToArray()); // existing bytes copied, never fabricated
        } finally { File.Delete(zip); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleLuaValidatesTheSelectedAppAndDeletesOnlyAfterInstall(bool success)
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "620.lua");
        File.WriteAllText(path, "addappid(620)\n");
        Assert.Equal(success, await DownloadedImportService.InstallDownloadedPackageAsync(path, 620, (_, _) => Task.FromResult(success), CancellationToken.None));
        Assert.Equal(!success, File.Exists(path));
        File.WriteAllText(path, "addappid(999)\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadedImportService.InstallDownloadedPackageAsync(path, 620,
            (_, _) => throw new Exception("wrong package must not install"), CancellationToken.None));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task AppIdAloneAutomaticallyUsesReadOnlySteamMetadataWithoutAnExistingLua()
    {
        var settings = new SettingsService(Path.Combine(_root, "settings")) { SteamPathOverride = Path.Combine(_root, "Steam") };
        var steam = new SteamService(settings);
        var vault = new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "vault"));
        string root = steam.EffectivePath!;
        Directory.CreateDirectory(Path.Combine(root, "appcache"));
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(steam.DepotCacheDir!);
        string key = new('b', 64);
        string config = Path.Combine(root, "config", "config.vdf");
        File.WriteAllText(config, $"\"depots\" {{ \"621\" {{ \"DecryptionKey\" \"{key}\" }} }}");
        var depot = new VdfTable();
        depot.EnsureTable("manifests").SetText("public", "123");
        var body = new VdfTable();
        body.EnsureTable("depots").Items.Add(VdfProperty.Table("621", depot));
        var app = new VdfTable();
        app.Items.Add(VdfProperty.Table("appinfo", body));
        using var blob = new MemoryStream();
        BinaryVdf.Write(blob, app, _ => 0, indexedKeys: false);
        string infoPath = Path.Combine(root, "appcache", "appinfo.vdf");
        using (var writer = new BinaryWriter(File.Create(infoPath))) {
            writer.Write(AppInfoFile.Magic27);
            writer.Write(1u);
            writer.Write(620);
            writer.Write(40 + (int)blob.Length);
            writer.Write(new byte[40]);
            writer.Write(blob.ToArray());
            writer.Write(0);
        }
        byte[] metadata = { 0x08, 0xED, 0x04, 0x10, 0x7B };
        byte[] manifest = new byte[8 + metadata.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(manifest, 0x1F4812BE);
        BinaryPrimitives.WriteUInt32LittleEndian(manifest.AsSpan(4), (uint)metadata.Length);
        metadata.CopyTo(manifest, 8);
        File.WriteAllBytes(Path.Combine(steam.DepotCacheDir!, "621_123.manifest"), manifest);
        byte[] configBefore = File.ReadAllBytes(config), infoBefore = File.ReadAllBytes(infoPath);
        string? zip = await new LocalPackageService(steam, vault).CreateAsync(620, CancellationToken.None);
        Assert.NotNull(zip);
        try {
            using (var archive = ZipFile.OpenRead(zip))
            {
                Assert.NotNull(archive.GetEntry("621_123.manifest"));
                using var reader = new StreamReader(archive.GetEntry("620.lua")!.Open());
                string lua = await reader.ReadToEndAsync();
                Assert.Contains("addappid(620)", lua);
                Assert.Contains($"addappid(621, 1, \"{key}\")", lua);
                Assert.Contains("setManifestid(621, \"123\"", lua);
            }
            Assert.Equal(configBefore, File.ReadAllBytes(config));
            Assert.Equal(infoBefore, File.ReadAllBytes(infoPath));
            Assert.False(File.Exists(Path.Combine(steam.StPlugInDir!, "620.lua")));
            var cache = new CacheService(Path.Combine(_root, "cache"));
            var installer = new LuaInstaller(steam, settings, cache, vault);
            long notified = 0;
            installer.Installed += id => notified = id;
            Assert.True(await DownloadedImportService.InstallDownloadedPackageAsync(zip, 620,
                (path, _) => Task.FromResult(installer.InstallZip(path, 620).LuaInstalled), CancellationToken.None));
            Assert.Contains(620L, cache.GetLoadedAppIds());
            Assert.Equal(620L, notified);
            Assert.True(File.Exists(Path.Combine(steam.StPlugInDir!, "620.lua")));
            Assert.False(File.Exists(zip));
        } finally { File.Delete(zip); }
    }

    [Fact]
    public async Task LocalButtonCreatesAndInstallsAnAppIdEntryWithoutRemoteRequestsOrCachedDepots()
    {
        var settings = new SettingsService(Path.Combine(_root, "settings")) { SteamPathOverride = Path.Combine(_root, "Steam") };
        var steam = new SteamService(settings);
        var vault = new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "vault"));
        var cache = new CacheService(Path.Combine(_root, "cache"));
        var installer = new LuaInstaller(steam, settings, cache, vault);
        var local = new LocalPackageService(steam, vault);
        var service = new WalftechService(local) {
            RunProvider = (_, _, _) => throw new Exception("Local add must never use a remote provider"),
            ImportPackage = (path, _) => Task.FromResult(installer.InstallLuaFile(path, 620).LuaInstalled)
        };
        var result = await service.DownloadLocalAsync(620);
        Assert.True(result.Installed);
        Assert.Null(result.Error);
        Assert.Equal(LuaToolsGui.Resources.Strings.Local_AddRegistered, result.Message);
        string path = Path.Combine(steam.StPlugInDir!, "620.lua");
        Assert.Contains("addappid(620)", File.ReadAllText(path));
        Assert.DoesNotContain("setManifestid", File.ReadAllText(path));
        Assert.False(Directory.Exists(steam.DepotCacheDir));
        Assert.Contains(620L, cache.GetLoadedAppIds());
    }

    [Fact]
    public async Task LocalButtonDoesNotJoinAnActiveRemoteRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool generated = false;
        var service = new WalftechService {
            RunProvider = (_, _, _) => { entered.SetResult(); return release.Task; },
            CreateLocalEntry = (_, _) => { generated = true; throw new Exception("must not generate"); }
        };
        var remote = service.DownloadAsync(620);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var local = await service.DownloadLocalAsync(620);
        Assert.False(local.Installed);
        Assert.Equal(LuaToolsGui.Resources.Strings.Local_AddBusy, local.Error);
        Assert.True(service.GetState(620)!.Busy);
        Assert.False(generated);
        release.SetResult(true);
        await remote;
    }

    [Fact]
    public async Task RepeatedLocalButtonRequestsShareOneLocalOperation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WalftechService.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = new WalftechService { RunSource = (source, _, _, _) =>
        {
            Assert.Equal(WalftechService.Source.Local, source);
            calls++;
            entered.SetResult();
            return release.Task;
        }};
        var first = service.DownloadLocalAsync(620);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(first, service.DownloadLocalAsync(620));
        release.SetResult(WalftechService.Result.Installed);
        Assert.True((await first).Installed);
        Assert.Equal(1, calls);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
