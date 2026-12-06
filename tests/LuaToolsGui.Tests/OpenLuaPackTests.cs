using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class OpenLuaPackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "OpenLuaPack-tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _outputs = [];

    internal static byte[] Manifest(long depot, ulong gid)
    {
        using var metadata = new MemoryStream();
        void Var(ulong value) { while (value >= 128) { metadata.WriteByte((byte)(value | 128)); value >>= 7; } metadata.WriteByte((byte)value); }
        metadata.WriteByte(8); Var((ulong)depot); metadata.WriteByte(16); Var(gid); metadata.WriteByte(40); Var(123456);
        byte[] result = new byte[16 + metadata.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(result, 0x71F617D0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), 0x1F4812BE);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), (uint)metadata.Length);
        metadata.ToArray().CopyTo(result, 16);
        return result;
    }

    private string Package(string scenario = "valid")
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry("sub/620.lua").Open()))
            writer.Write(scenario == "bare" ? "addappid(620)\n" :
                $"addappid({(scenario == "wrong-app" ? 730 : 620)})\naddappid(621, 1, \"{new string('a', scenario == "bad-key" ? 63 : 64)}\")\nsetManifestid(621, \"123\", 0)\n");
        if (scenario != "missing")
        {
            using var manifest = archive.CreateEntry("../../621_123.manifest").Open();
            if (scenario == "wrapped")
            {
                using var inner = new ZipArchive(manifest, ZipArchiveMode.Create);
                using var body = inner.CreateEntry("manifest").Open();
                body.Write(Manifest(621, 123));
            }
            else manifest.Write(scenario == "corrupt" ? [1, 2, 3] : Manifest(scenario == "wrong-depot" ? 999 : 621, scenario == "wrong-gid" ? 456UL : 123UL));
        }
        return path;
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrapped")]
    public async Task FreshProviderArchiveIsRebuiltWithRealManifestIdentityAndCanInstallIntoAnEmptySteamDirectory(string scenario)
    {
        string input = Package(scenario);
        byte[] original = File.ReadAllBytes(input);
        string output = await OpenLuaPackService.CreateFromDownloadAsync(input, 620, CancellationToken.None);
        _outputs.Add(output);
        using (var archive = ZipFile.OpenRead(output))
        {
            Assert.Equal(new[] { "620.lua", "621_123.manifest" }, archive.Entries.Select(e => e.FullName));
            using var reader = new StreamReader(archive.GetEntry("620.lua")!.Open());
            string lua = await reader.ReadToEndAsync();
            Assert.Contains("OpenLuaPack", lua);
            Assert.Contains("setManifestid(621, \"123\", 123456)", lua);
        }
        var settings = new SettingsService(Path.Combine(_root, "profile")) { SteamPathOverride = Path.Combine(_root, "empty-Steam"), AutoUpdateApps = false };
        var steam = new SteamService(settings);
        var cache = new CacheService(Path.Combine(_root, "empty-cache"));
        var installer = new LuaInstaller(steam, settings, cache, new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "empty-vault")));
        var result = installer.InstallZip(output, 620);
        Assert.True(result.LuaInstalled);
        Assert.Equal(1, result.ManifestCount);
        Assert.True(ManifestFile.Matches(Path.Combine(steam.DepotCacheDir!, "621_123.manifest"), 621, "123"));
        Assert.Contains(620L, cache.GetLoadedAppIds());
        Assert.Equal(original, File.ReadAllBytes(input));
        Assert.False(File.Exists(Path.Combine(_root, "621_123.manifest")));
    }

    [Theory]
    [InlineData("bare")]
    [InlineData("missing")]
    [InlineData("bad-key")]
    [InlineData("wrong-app")]
    [InlineData("wrong-depot")]
    [InlineData("wrong-gid")]
    [InlineData("corrupt")]
    public async Task IncompleteOrUnrelatedProviderDataCannotBecomeASuccessfulPackage(string scenario) =>
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenLuaPackService.CreateFromDownloadAsync(Package(scenario), 620, CancellationToken.None));

    [Fact]
    public async Task OpenLuaPackNeverFallsBackToLocalRegistrationOrCachedData()
    {
        var sources = new List<WalftechService.Source>();
        using var flow = new WalftechService {
            RunSource = (source, _, _, _) => { sources.Add(source); return Task.FromResult(WalftechService.Result.UnsupportedPackage); },
            CreateLocalEntry = (_, _) => throw new Exception("must not register locally"),
            CreateLocalPackage = (_, _) => throw new Exception("must not read local caches")
        };
        var state = await flow.DownloadOpenLuaPackAsync(620);
        Assert.False(state.Installed);
        Assert.Equal(new[] { WalftechService.Source.Walftech, WalftechService.Source.OpenLua, WalftechService.Source.Remlua }, sources);
        Assert.Equal(LuaToolsGui.Resources.Strings.OpenLuaPack_NoCompletePackage, state.Error);
    }

    [Fact]
    public async Task DesktopOpenModeUsesTheLiveProviderPathAndDoesNotReadTheVault()
    {
        var settings = new SettingsService(Path.Combine(_root, "profile")) { LocalAddMode = SettingsService.OpenLuaPack };
        var steam = new SteamService(settings);
        using var flow = new WalftechService(new LocalPackageService(steam, new LuaVault(() => null, Path.Combine(_root, "vault")), settings)) {
            CreateLocalEntry = (_, _) => throw new Exception("must not use registration"),
            RunSource = (source, _, _, _) => { Assert.Equal(WalftechService.Source.Walftech, source); return Task.FromResult(WalftechService.Result.Installed); }
        };
        Assert.True((await flow.DownloadLocalAsync(620)).Installed);
    }

    [Fact]
    public async Task RetryRetainsTheLiveOpenLuaPackModeAndNeverEntersTheNormalFallbackChain()
    {
        int calls = 0;
        using var flow = new WalftechService {
            RunProvider = (_, _, _) => throw new Exception("must retain OpenLuaPack mode"),
            RunSource = (_, _, _, _) => { calls++; return Task.FromResult(WalftechService.Result.Installed); }
        };
        await flow.DownloadOpenLuaPackAsync(620);
        Assert.True((await flow.RetryDownloadAsync(620)).Installed);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task VerificationRefusalAndCancellationStopTheLiveProviderChain(int outcome)
    {
        int calls = 0;
        using var flow = new WalftechService { RunSource = (_, _, _, _) => { calls++; return Task.FromResult((WalftechService.Result)outcome); } };
        Assert.False((await flow.DownloadOpenLuaPackAsync(620)).Installed);
        Assert.Equal(1, calls);
    }

    public void Dispose()
    {
        foreach (string output in _outputs) Directory.Delete(Path.GetDirectoryName(output)!, true);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
