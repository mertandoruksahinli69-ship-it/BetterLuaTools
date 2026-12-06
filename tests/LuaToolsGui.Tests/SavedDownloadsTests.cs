using System.IO;
using System.IO.Compression;
using System.Text.Json;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class SavedDownloadsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-saved-downloads", Guid.NewGuid().ToString("N"));
    private DownloadedPackagesService Store() => new(Path.Combine(_root, "saved"));
    private string Package(long id = 620)
    {
        string directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, id + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(id + ".lua").Open());
        writer.Write($"addappid({id})\n");
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedPackagesSurviveBothSuccessfulAndDeclinedImportsAndCanBeReinstalledAfterRestart(bool success)
    {
        var store = Store();
        string path = Package();
        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal(success, await DownloadedImportService.InstallDownloadedPackageAsync(path, 620,
            (_, _) => Task.FromResult(success), CancellationToken.None, store, "Walftech"));
        Assert.Equal(!success, File.Exists(path));
        var reopened = Store();
        var saved = Assert.Single(reopened.Read());
        Assert.Equal(success ? DownloadedPackagesService.PackageState.Installed : DownloadedPackagesService.PackageState.Ready, saved.State);
        Assert.Equal(bytes, File.ReadAllBytes(reopened.PayloadPath(saved)));
        int imports = 0;
        Assert.True(await reopened.InstallAsync(saved.Id, (payload, _) =>
        {
            Assert.Equal(bytes, File.ReadAllBytes(payload));
            imports++;
            return Task.FromResult(true);
        }, CancellationToken.None));
        Assert.Equal(1, imports);
        Assert.True(File.Exists(reopened.PayloadPath(saved)));
    }

    [Fact]
    public async Task InstallerFailureKeepsAValidatedPackageAvailableForRetry()
    {
        var store = Store();
        string path = Package();
        await Assert.ThrowsAsync<IOException>(() => DownloadedImportService.InstallDownloadedPackageAsync(path, 620,
            (_, _) => throw new IOException("fixture installer failed"), CancellationToken.None, store, "OpenLua"));
        Assert.True(File.Exists(path));
        Assert.Equal(DownloadedPackagesService.PackageState.Ready, Assert.Single(Store().Read()).State);
    }

    [Fact]
    public async Task UnrelatedPackagesNeverEnterTheSavedListOrInstaller()
    {
        var store = Store();
        string wrong = Package(730);
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadedImportService.InstallDownloadedPackageAsync(wrong, 620,
            (_, _) => throw new Exception("must not install"), CancellationToken.None, store));
        Assert.Empty(store.Read());
        Assert.True(File.Exists(wrong));
    }

    [Fact]
    public async Task SavedFileTamperingIsDetectedBeforeAnyInstall()
    {
        var store = Store();
        await DownloadedImportService.InstallDownloadedPackageAsync(Package(), 620,
            (_, _) => Task.FromResult(false), CancellationToken.None, store);
        var package = Assert.Single(store.Read());
        File.WriteAllBytes(store.PayloadPath(package), new byte[package.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(package.Id,
            (_, _) => throw new Exception("must not install changed bytes"), CancellationToken.None));
        Assert.Equal(DownloadedPackagesService.PackageState.Invalid, Assert.Single(store.Read()).State);
    }

    [Fact]
    public async Task ACancelledSavedImportStaysRetryableAndNeverDeletesTheFile()
    {
        var store = Store();
        await DownloadedImportService.InstallDownloadedPackageAsync(Package(), 620,
            (_, _) => Task.FromResult(false), CancellationToken.None, store);
        var package = Assert.Single(store.Read());
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.InstallAsync(package.Id,
            (_, _) => throw new OperationCanceledException(), CancellationToken.None));
        Assert.Equal(DownloadedPackagesService.PackageState.Ready, Assert.Single(Store().Read()).State);
        Assert.True(File.Exists(store.PayloadPath(package)));
    }

    [Fact]
    public async Task AProcessRestartRecoversAnUnfinishedInstallWithoutChangingCredentials()
    {
        var store = Store();
        await DownloadedImportService.InstallDownloadedPackageAsync(Package(), 620,
            (_, _) => Task.FromResult(false), CancellationToken.None, store);
        var package = Assert.Single(store.Read());
        string auth = Path.Combine(_root, "auth.dat");
        string settings = Path.Combine(_root, "settings.json");
        byte[] encryptedSession = Enumerable.Range(0, 256).Select(x => (byte)x).ToArray();
        File.WriteAllBytes(auth, encryptedSession);
        File.WriteAllText(settings, "{\"HubcapApiKey\":\"fixture-key\",\"ContinueAsGuest\":false}");
        string previousSettings = File.ReadAllText(settings);
        store.Mark(package, DownloadedPackagesService.PackageState.Installing);
        Assert.Equal(DownloadedPackagesService.PackageState.Installing, Assert.Single(store.Read()).State);
        Assert.Equal(DownloadedPackagesService.PackageState.Ready, Assert.Single(Store().Read()).State);
        Assert.Equal(encryptedSession, File.ReadAllBytes(auth));
        Assert.Equal(previousSettings, File.ReadAllText(settings));
    }

    [Fact]
    public async Task SavedReinstallUsesTheProviderQueueWithoutAnyNetworkProvider()
    {
        var store = Store();
        await DownloadedImportService.InstallDownloadedPackageAsync(Package(), 620,
            (_, _) => Task.FromResult(false), CancellationToken.None, store);
        var saved = Assert.Single(store.Read());
        using var service = new WalftechService(savedPackages: store) {
            RunProvider = (_, _, _) => throw new Exception("must not download again"),
            ImportPackage = (path, _) => { Assert.True(File.Exists(path)); return Task.FromResult(true); }
        };
        var state = await service.InstallSavedAsync(saved.Id);
        Assert.True(state.Installed);
        Assert.Equal(LuaToolsGui.Resources.Strings.Walftech_Installed, state.Message);
        Assert.True(File.Exists(store.PayloadPath(saved)));
    }

    [Fact]
    public async Task RetryCancelsAndAwaitsTheOldDownloadBeforeStartingTheReplacement()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, active = 0, maximum = 0;
        using var service = new WalftechService { RunProvider = async (_, _, ct) =>
        {
            int running = Interlocked.Increment(ref active);
            maximum = Math.Max(maximum, running);
            int attempt = Interlocked.Increment(ref calls);
            try
            {
                if (attempt == 1) { entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                return true;
            }
            finally { Interlocked.Decrement(ref active); }
        }};
        var first = service.DownloadAsync(620);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await service.RetryDownloadAsync(620).WaitAsync(TimeSpan.FromSeconds(5))).Installed);
        Assert.False((await first).Installed);
        Assert.Equal(2, calls);
        Assert.Equal(1, maximum);
    }

    [Fact]
    public async Task SettingsRetryButtonRunsTheRealRetryFlowAndRetainsTheRowWhileProgressChanges()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string>? report = null;
        int calls = 0;
        using var service = new WalftechService { RunProvider = async (_, progress, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { report = progress; entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            return true;
        }};
        var vm = new SavedDownloadsViewModel(Store(), service, new SteamAppListCache());
        var first = service.DownloadAsync(620);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var row = Assert.Single(vm.Operations);
        report!("10 KB / 20 KB");
        Assert.Same(row, Assert.Single(vm.Operations));
        await vm.RetryDownloadCommand.ExecuteAsync(620L).WaitAsync(TimeSpan.FromSeconds(5));
        await first;
        Assert.Equal(2, calls);
        Assert.Empty(vm.Operations);
    }

    [Fact]
    public void CorruptOrEscapingMetadataIsIgnoredWithoutAccessingOtherFiles()
    {
        var store = Store();
        store.EnsureDirectory();
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(store.Root, id);
        Directory.CreateDirectory(directory);
        var forged = new DownloadedPackagesService.Package(id, 620, "fixture", "../../auth.dat", new string('0', 64), 10,
            DateTimeOffset.UtcNow, DownloadedPackagesService.PackageState.Ready);
        File.WriteAllText(Path.Combine(directory, "package.json"), JsonSerializer.Serialize(forged));
        Assert.Empty(store.Read());
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
