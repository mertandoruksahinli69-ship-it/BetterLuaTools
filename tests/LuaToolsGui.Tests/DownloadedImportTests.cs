using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.IO.Compression;
using System.Net.Http;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using LuaToolsGui.Views;
using Microsoft.Web.WebView2.Core;
using Xunit;

namespace LuaToolsGui.Tests;

[Collection("Walftech UI")]
public sealed class DownloadedImportTests : IDisposable
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr handle);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "LuaTools-import-tests", Guid.NewGuid().ToString("N"));

    private LuaInstaller Installer()
    {
        Directory.CreateDirectory(_root);
        var settings = new SettingsService(Path.Combine(_root, "profile"))
            { SteamPathOverride = Path.Combine(_root, "Steam"), AutoUpdateApps = false };
        var steam = new SteamService(settings);
        var cache = new CacheService(Path.Combine(_root, "cache"));
        var vault = new LuaVault(() => steam.StPlugInDir, Path.Combine(_root, "vault"));
        return new LuaInstaller(steam, settings, cache, vault);
    }

    private static void WritePackage(Stream stream, params string[] names)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        foreach (string name in names)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(name.EndsWith(".lua") ? "addappid(620)\n" : "test manifest bytes");
        }
    }

    [Theory]
    [InlineData("620.lua", "999.lua")]
    [InlineData("readme.txt", "file.exe")]
    public void UnrelatedOrMixedGamePackagesAreRejected(string first, string second)
    {
        using var stream = new MemoryStream();
        WritePackage(stream, first, second);
        stream.Position = 0;
        Assert.Null(DownloadedImportService.PackageAppId(stream));
    }

    [Fact]
    public async Task LocalOverwriteConfirmationDoesNotWaitForDepotServer()
    {
        var installer = Installer();
        string initial = Path.Combine(_root, "620.lua");
        File.WriteAllText(initial, "addappid(620)\n");
        Assert.True(installer.InstallLuaFile(initial, 620).LuaInstalled);
        File.WriteAllText(initial, "addappid(620)\naddappid(621,0,\"abcd\")\n");
        var never = new TaskCompletionSource<HttpResponseMessage>();
        var cache = new CacheService(Path.Combine(_root, "cache"));
        var drop = new DropInstallViewModel(installer, new SteamAppListCache(),
            new SteamAppInfoCache(cache, NullLogger<SteamAppInfoCache>.Instance),
            new SteamDepotInfo(new PendingHandler(never.Task)));

        await drop.HandleDropAsync(new[] { initial }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(drop.IsConfirming);
        Assert.False(drop.LastImportSucceeded);
        Assert.DoesNotContain("621", File.ReadAllText(Path.Combine(_root, "Steam", "config", "stplug-in", "620.lua")));
        await drop.ConfirmOverwriteCommand.ExecuteAsync(null);
        Assert.False(drop.IsConfirming);
        Assert.True(drop.LastImportSucceeded);
        Assert.Contains("621", File.ReadAllText(Path.Combine(_root, "Steam", "config", "stplug-in", "620.lua")));
        never.TrySetResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadedZipIsDeletedOnlyAfterSuccessfulInstallation(bool success)
    {
        var installer = Installer();
        string zip = Path.Combine(_root, "620.zip");
        using (var stream = File.Create(zip)) WritePackage(stream, "620.lua", "621_12345.manifest");
        bool installed = await DownloadedImportService.InstallDownloadedPackageAsync(zip, 620,
            (path, _) => Task.FromResult(success && installer.InstallZip(path, 620).LuaInstalled), CancellationToken.None);
        Assert.Equal(success, installed);
        Assert.Equal(!success, File.Exists(zip));
    }

    [Fact]
    public async Task MismatchedDownloadNeverInstallsOrDeletes()
    {
        Directory.CreateDirectory(_root);
        string zip = Path.Combine(_root, "620.zip");
        using (var stream = File.Create(zip)) WritePackage(stream, "999.lua");
        bool called = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadedImportService.InstallDownloadedPackageAsync(zip, 620,
            (_, _) => { called = true; return Task.FromResult(true); }, CancellationToken.None));
        Assert.False(called);
        Assert.True(File.Exists(zip));
    }

    [Theory]
    [InlineData("https://walftech.com/generator.html?appid=620", true)]
    [InlineData("https://walftech.com.evil.invalid/generator.html", false)]
    [InlineData("https://evil.invalid/", false)]
    [InlineData("http://walftech.com/", false)]
    [InlineData("file:///C:/anything.html", false)]
    public void EmbeddedClientOnlyUsesTheProviderOrigin(string url, bool allowed) =>
        Assert.Equal(allowed, WalftechDownloadWindow.IsProviderDocument(url));

    [Fact]
    public async Task EmbeddedClientDownloadsInstallsAndDeletesZip_UsingLocalWebsiteFixture()
    {
        var installer = Installer();
        string fixture = Path.Combine(_root, "site");
        Directory.CreateDirectory(fixture);
        using var archive = new MemoryStream();
        WritePackage(archive, "620.lua", "621_12345.manifest");
        byte[] payload = archive.ToArray();
        File.WriteAllText(Path.Combine(fixture, "generator.html"), """
            <!doctype html><html><body>
            <input id="appid-input" value="620"><button id="submit-button">Generate</button>
            <script>
            document.getElementById('submit-button').onclick = () => {
              const popup = window.open('https://ads.test.invalid/ad', '_blank');
              if (!popup || popup.closed) return;
              location.href = '/package.zip';
            };
            </script></body></html>
            """);
        var savedPackages = new DownloadedPackagesService(Path.Combine(_root, "saved-packages"));
        var completion = new TaskCompletionSource<(bool Installed, bool Deleted, bool Blocked, string Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Application? application = null;
            try
            {
                application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                _ = System.Reflection.Assembly.Load("Wpf.Ui");
                application.Resources = (ResourceDictionary)XamlReader.Parse("""
                    <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        xmlns:ui="http://schemas.lepo.co/wpfui/2022/xaml">
                        <ResourceDictionary.MergedDictionaries><ui:ThemesDictionary Theme="Dark" /><ui:ControlsDictionary /></ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                    """);
                string? downloaded = null;
                string lastStatus = "";
                bool installed = false;
                bool blockedReported = false;
                var window = new WalftechDownloadWindow(620, (path, _) =>
                {
                    Assert.All(application.Windows.Cast<Window>(), host =>
                        Assert.False(IsWindowVisible(new WindowInteropHelper(host).Handle), "Native WebView2 host must be hidden"));
                    downloaded = path;
                    installed = installer.InstallZip(path, 620).LuaInstalled;
                    return Task.FromResult(installed);
                }, status => lastStatus = status)
                {
                    SavedPackages = savedPackages,
                    UserDataFolder = Path.Combine(_root, "webview-profile"),
                    ConfigureBrowser = core =>
                    {
                        core.AddWebResourceRequestedFilter("https://walftech.com/*", CoreWebView2WebResourceContext.All);
                        core.WebResourceRequested += (_, args) =>
                        {
                            // An attachment produces NavigationCompleted(ConnectionAborted) before
                            // DownloadStarting, just like the live provider's download navigation.
                            bool package = new Uri(args.Request.Uri).AbsolutePath == "/package.zip";
                            Stream body = package ? new MemoryStream(payload)
                                : File.OpenRead(Path.Combine(fixture, "generator.html"));
                            args.Response = core.Environment.CreateWebResourceResponse(body, 200, "OK", package
                                ? "Content-Type: application/zip\r\nContent-Disposition: attachment; filename=Walftech-Manifest-620.zip"
                                : "Content-Type: text/html");
                        };
                    },
                };
                Assert.Equal(0, window.Opacity);
                Assert.False(window.ShowInTaskbar);
                Assert.False(window.ShowActivated);
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
                timer.Tick += (_, _) => window.Close();
                window.Closed += (_, _) =>
                {
                    timer.Stop();
                    string blockedStatus = "";
                    var blockedWindow = new WalftechDownloadWindow(621, (_, _) => throw new Exception("Blocked download must not install"), status => blockedStatus = status)
                    {
                        UserDataFolder = Path.Combine(_root, "webview-profile"),
                        ConfigureBrowser = core =>
                        {
                            Assert.All(application.Windows.Cast<Window>(), host =>
                                Assert.False(IsWindowVisible(new WindowInteropHelper(host).Handle)));
                            core.AddWebResourceRequestedFilter("https://walftech.com/*", CoreWebView2WebResourceContext.All);
                            core.WebResourceRequested += (_, args) => args.Response = core.Environment.CreateWebResourceResponse(
                                new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<html><body>AD BLOCKER DETECTED<h1>Download blocked</h1>Disable your ad blocker</body></html>")),
                                200, "OK", "Content-Type: text/html");
                        }
                    };
                    var gateTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
                    gateTimeout.Tick += (_, _) => blockedWindow.Close();
                    blockedWindow.Closed += async (_, _) =>
                    {
                        gateTimeout.Stop();
                        blockedReported = blockedStatus == LuaToolsGui.Resources.Strings.Walftech_DownloadBlocked && !blockedWindow.Succeeded;
                        try
                        {
                            await VerifyFallbackClients(application, installer, payload);
                            await VerifyParallelClients(application, installer);
                        }
                        catch (Exception ex) { completion.TrySetException(ex); }
                        application.Shutdown();
                    };
                    gateTimeout.Start();
                    blockedWindow.Show();
                };
                timer.Start();
                application.Run(window);
                completion.TrySetResult((installed, downloaded is not null && !File.Exists(downloaded), blockedReported, lastStatus));
            }
            catch (Exception ex) { completion.TrySetException(ex); application?.Shutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(240));
        Assert.True(result.Installed, result.Status);
        Assert.True(result.Deleted, "Downloaded ZIP was not cleaned up: " + result.Status);
        Assert.True(result.Blocked, "Provider verification refusal was not detected before the test deadline.");
        var saved = Assert.Single(savedPackages.Read());
        Assert.Equal(DownloadedPackagesService.PackageState.Installed, saved.State);
        Assert.Equal(payload, File.ReadAllBytes(savedPackages.PayloadPath(saved)));
        Assert.True(File.Exists(Path.Combine(_root, "Steam", "config", "stplug-in", "620.lua")));
        Assert.True(File.Exists(Path.Combine(_root, "Steam", "depotcache", "621_12345.manifest")));
    }

    private static async Task VerifyParallelClients(Application application, LuaInstaller installer)
    {
        using var session = new ProviderBrowserSession();
        var profiles = new HashSet<string>();
        var windows = new List<WalftechDownloadWindow>();
        try
        {
            foreach (long id in new long[] { 620, 730, 440 })
            {
                using var bytes = new MemoryStream();
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var writer = new StreamWriter(zip.CreateEntry($"{id}.lua").Open()))
                        writer.Write($"addappid({id})\naddappid({id + 1}, 1, \"{new string('a', 64)}\")\nsetManifestid({id + 1}, \"123\", 0)\n");
                    using var manifest = zip.CreateEntry($"{id + 1}_123.manifest").Open();
                    manifest.Write(OpenLuaPackTests.Manifest(id + 1, 123));
                }
                byte[] payload = bytes.ToArray();
                string html = $$"""
                    <html><body><input id="appid-input" value="{{id}}"><button id="submit-button">Generate</button>
                    <script>
                    document.cookie='selected={{id}}; path=/';
                    document.getElementById('submit-button').onclick=()=>{
                      if (document.cookie !== 'selected={{id}}') return;
                      location.href='/{{id}}.zip';
                    };
                    </script></body></html>
                    """;
                var host = new WalftechDownloadWindow(id,
                    (path, _) =>
                    {
                        using var packed = ZipFile.OpenRead(path);
                        using var reader = new StreamReader(packed.GetEntry(id + ".lua")!.Open());
                        Assert.Contains("OpenLuaPack", reader.ReadToEnd());
                        Assert.NotNull(packed.GetEntry($"{id + 1}_123.manifest"));
                        return Task.FromResult(installer.InstallZip(path, id).LuaInstalled);
                    }, _ => { })
                {
                    RequireDepotData = true,
                    BrowserSession = session,
                    TimeoutOverride = _ => TimeSpan.FromSeconds(45),
                    ConfigureBrowser = core =>
                    {
                        Assert.True(core.Profile.IsInPrivateModeEnabled);
                        Assert.True(profiles.Add(core.Profile.ProfileName), "Each game must have its own browser session");
                        Assert.All(application.Windows.Cast<Window>(), window =>
                            Assert.False(IsWindowVisible(new WindowInteropHelper(window).Handle)));
                        core.AddWebResourceRequestedFilter("https://walftech.com/*", CoreWebView2WebResourceContext.All);
                        core.WebResourceRequested += (_, args) =>
                        {
                            bool package = new Uri(args.Request.Uri).AbsolutePath == $"/{id}.zip";
                            args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(package ? payload
                                : System.Text.Encoding.UTF8.GetBytes(html)), 200, "OK", package
                                ? $"Content-Type: application/zip\r\nContent-Disposition: attachment; filename={id}.zip"
                                : "Content-Type: text/html");
                        };
                    }
                };
                windows.Add(host);
                host.Show();
            }
            await Task.WhenAll(windows.Select(window => window.Completion)).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(3, profiles.Count);
            Assert.All(windows, window => Assert.True(window.Succeeded, "Parallel fixture: " + window.Outcome));
        }
        finally
        {
            foreach (var window in windows) if (!window.Completion.IsCompleted) window.Close();
        }
    }

    private async Task VerifyFallbackClients(Application application, LuaInstaller installer, byte[] payload)
    {
        foreach (var (source, scenario) in new[] {
            (WalftechService.Source.OpenLua, "blob"),
            (WalftechService.Source.Remlua, "popup"),
            (WalftechService.Source.OpenLua, "missing"),
            (WalftechService.Source.Remlua, "missing"),
            (WalftechService.Source.OpenLua, "500"),
            (WalftechService.Source.Remlua, "504")
        })
        {
            var finished = new TaskCompletionSource<WalftechService.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            string status = "", trace = "";
            string? downloaded = null;
            var host = new WalftechDownloadWindow(620, (path, _) =>
            {
                Assert.All(application.Windows.Cast<Window>(), window =>
                    Assert.False(IsWindowVisible(new WindowInteropHelper(window).Handle)));
                downloaded = path;
                var result = Path.GetExtension(path) == ".lua"
                    ? installer.InstallLuaFile(path, 620) : installer.InstallZip(path, 620);
                return Task.FromResult(result.LuaInstalled);
            }, value => status = value)
            {
                Provider = source,
                UserDataFolder = Path.Combine(_root, "webview-profile"),
                ConfigureBrowser = core =>
                {
                    core.NavigationStarting += (_, e) => trace += " Navigate:" + e.Uri + ";";
                    core.DownloadStarting += (_, e) => trace += " Download:" + e.ResultFilePath + ";";
                    core.WindowCloseRequested += (_, _) => trace += " WindowCloseRequested;";
                    core.PermissionRequested += (_, e) => trace += " Permission:" + e.PermissionKind + ";";
                    core.GetDevToolsProtocolEventReceiver("Runtime.exceptionThrown").DevToolsProtocolEventReceived += (_, e) => trace += e.ParameterObjectAsJson;
                    _ = core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
                    core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += (_, args) =>
                    {
                        var uri = new Uri(args.Request.Uri);
                        if (!WalftechDownloadWindow.IsSourceDocument(args.Request.Uri, source)) return;
                        if (uri.AbsolutePath == "/package.zip") {
                            args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(payload), 200, "OK",
                                "Content-Type: application/zip\r\nContent-Disposition: attachment; filename=620.zip");
                            return;
                        }
                        string html = scenario switch {
                            "blob" => """
                                <html><body><button onclick="const a=document.createElement('a');a.href=window.URL.createObjectURL(new Blob(['addappid(620)\n'],{type:'text/plain'}));a.download='620.lua';document.body.appendChild(a);a.click();a.remove();">Download</button></body></html>
                                """,
                            "popup" when uri.Host == "short.walftech.com" => "<html><script>location.href='https://remlua.com/package.zip';</script></html>",
                            "popup" => """
                                <html><body><input id="game-id"><button id="download-btn" onclick="window.open('https://short.walftech.com/fixture','_blank')">GENERATE</button><div id="status-msg"></div></body></html>
                                """,
                            "missing" when source == WalftechService.Source.OpenLua => "<html><body><div role=\"dialog\">Uh oh! Test game is currently not available on here.</div></body></html>",
                            "missing" => "<html><body><div id='status-msg' class='status-error'>Error: ID not found in our database.</div></body></html>",
                            _ => "<html><body>Service error</body></html>"
                        };
                        int code = int.TryParse(scenario, out int error) ? error : 200;
                        args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)),
                            code, code == 200 ? "OK" : "Service error", "Content-Type: text/html");
                    };
                }
            };
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            timeout.Tick += (_, _) => host.Close();
            host.Closed += (_, _) => { timeout.Stop(); finished.TrySetResult(host.Outcome); };
            timeout.Start();
            host.Show();
            var result = await finished.Task;
            if (scenario is "blob" or "popup") {
                Assert.True(result == WalftechService.Result.Installed, $"{source}/{scenario}: {result}; {status}; {trace}");
                Assert.NotNull(downloaded);
                Assert.False(File.Exists(downloaded), status);
            } else if (scenario == "missing") {
                Assert.Equal(WalftechService.Result.Unavailable, result);
                Assert.Null(downloaded);
            } else {
                Assert.Equal(WalftechService.Result.Failed, result);
                Assert.Null(downloaded);
                Assert.Equal(LuaToolsGui.Resources.Strings.Add_Err_Download, status);
            }
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* WebView browser shutdown can briefly retain its temporary profile */ }
    }

    private sealed class PendingHandler(Task<HttpResponseMessage> pending) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => pending;
    }
}

[CollectionDefinition("Walftech UI", DisableParallelization = true)]
public sealed class WalftechUiCollection;
