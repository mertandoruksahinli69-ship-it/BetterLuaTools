using System.Text.Json;
using LuaToolsGui.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using LuaToolsGui.Views;
using Xunit;

namespace LuaToolsGui.Tests;

public class WalftechServiceTests
{
    [Fact]
    public async Task DesktopJoiningPluginRequestReceivesProgressAndCompletion()
    {
        Action<string>? progress = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new WalftechService { RunProvider = (_, report, _) =>
        {
            progress = report;
            entered.SetResult();
            return release.Task;
        }};
        var first = service.DownloadAsync(730);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var messages = new List<string>();
        Assert.Same(first, service.DownloadAsync(730, messages.Add));
        progress!("42 KB / 50 KB");
        progress("Installed");
        release.SetResult(true);
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(2))).Installed);
        Assert.Contains("42 KB / 50 KB", messages);
        Assert.Equal("Installed", messages.Last());
    }

    [Fact]
    public async Task BrokenProgressListenerDoesNotFailTheDownloadOrOtherListeners()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string>? progress = null;
        var service = new WalftechService { RunProvider = (_, report, _) =>
        {
            progress = report;
            entered.SetResult();
            return release.Task;
        }};
        var first = service.DownloadAsync(620, _ => throw new Exception("listener-secret"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var messages = new List<string>();
        _ = service.DownloadAsync(620, messages.Add);
        progress!("Downloaded");
        release.SetResult(true);
        var state = await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(state.Installed);
        Assert.Null(state.Error);
        Assert.Equal("Downloaded", messages.Last());
    }

    [Fact]
    public async Task UnavailableGameStopsWithTheProviderMessageAndCanBeRetried()
    {
        int calls = 0;
        var service = new WalftechService { RunProvider = (_, report, _) =>
        {
            calls++;
            report(LuaToolsGui.Resources.Strings.Walftech_Unavailable);
            return Task.FromResult(false);
        }};
        var state = await service.DownloadAsync(5251110);
        Assert.False(state.Busy);
        Assert.False(state.Installed);
        Assert.Equal(LuaToolsGui.Resources.Strings.Walftech_Unavailable, state.Error);
        await service.DownloadAsync(5251110);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void EarlierWalftechOnlyCacheRestoresTheOriginalLuaToolsAction()
    {
        string script = CefInjectorService.ComposeFrontend(CefInjectorService.BuildBetterSteamToolsScript());
        Assert.Contains("function addLuaToolsButton", script);
        Assert.Contains("StartLuaToolsAdd", script);
        Assert.Contains("StartWalftechAdd", script);
        Assert.DoesNotContain("__BST_TEXT__", script);
    }

    [Fact]
    public async Task DesktopAndPluginDeduplicateTheSameGame()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = new WalftechService { RunProvider = (_, report, _) =>
        { Interlocked.Increment(ref calls); report("Downloading"); return release.Task; } };
        Task<WalftechService.State> first = service.DownloadAsync(620);
        Assert.Same(first, service.DownloadAsync(620));
        Assert.True(service.GetState(620)!.Busy);
        release.SetResult(true);
        var result = await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Installed);
        Assert.False(result.Busy);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CancelledQueuedRequestNeverStartsAProviderWindow()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = new WalftechService { RunProvider = (_, _, _) =>
        { if (Interlocked.Increment(ref calls) == WalftechService.ParallelDownloads) entered.SetResult(); return release.Task; } };
        var running = Enumerable.Range(620, WalftechService.ParallelDownloads).Select(id => service.DownloadAsync(id)).ToArray();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var queued = service.DownloadAsync(730);
        service.Cancel(730);
        var cancelled = await queued.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(cancelled.Busy);
        Assert.False(cancelled.Installed);
        Assert.Null(cancelled.Error);
        Assert.Equal(WalftechService.ParallelDownloads, calls);
        release.SetResult(true);
        await Task.WhenAll(running);
    }

    [Fact]
    public async Task PluginBridgeUsesWalftechWithoutAnAccountOrOtherSources()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new WalftechService { RunProvider = (_, _, _) => release.Task };
        using var services = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
        var server = new HttpServerService(null!, null!, null!, services, NullLogger<HttpServerService>.Instance);
        var (code, body) = server.HandleWalftech(730, "start");
        Assert.Equal(200, code);
        using var started = JsonDocument.Parse(body);
        Assert.True(started.RootElement.GetProperty("busy").GetBoolean());
        var completion = service.DownloadAsync(730);
        release.SetResult(true);
        await completion;
        using var status = JsonDocument.Parse(server.HandleWalftech(730, "status").Item2);
        Assert.True(status.RootElement.GetProperty("installed").GetBoolean());
        Assert.False(status.RootElement.GetProperty("busy").GetBoolean());
        Assert.Equal(400, server.HandleWalftech(0, "start").Item1);
    }

    [Fact]
    public async Task ProviderFailureIsReportedWithoutLeakingItsException()
    {
        var service = new WalftechService { RunProvider = (_, _, _) => throw new Exception("secret-token") };
        var state = await service.DownloadAsync(730);
        Assert.False(state.Installed);
        Assert.False(state.Busy);
        Assert.Equal(LuaToolsGui.Resources.Strings.Add_Err_Download, state.Error);
        Assert.DoesNotContain("secret-token", state.Message);
    }

    [Theory]
    [InlineData("https://store.steampowered.com/app/730/", "Steam", true)]
    [InlineData("https://store.steampowered.com/", "Steam", true)]
    [InlineData("https://steamloopback.host/index.html", "SharedJSContext", false)]
    [InlineData("https://steamloopback.host/index.html", "Steam", true)]
    [InlineData("about:blank?browserType=4", "Steam", true)]
    [InlineData("https://store.steampowered.com.evil.invalid/app/730/", "Steam", false)]
    [InlineData("https://example.com/app/730/", "Steam", false)]
    public void InjectionOnlyTargetsSteam(string url, string title, bool allowed) =>
        Assert.Equal(allowed, CefInjectorService.IsSteamPage(new CefTabInfo { Url = url, Title = title }));

    [Theory]
    [InlineData("https://al5sm.com/tag.min.js", CoreWebView2WebResourceContext.Script, true)]
    [InlineData("https://ads.omg10.com/frame", CoreWebView2WebResourceContext.Document, true)]
    [InlineData("https://cases.example.invalid/frame", CoreWebView2WebResourceContext.Document, true)]
    [InlineData("https://walftech.com/generator.html", CoreWebView2WebResourceContext.Document, false)]
    [InlineData("https://cloud.walftech.com/api", CoreWebView2WebResourceContext.XmlHttpRequest, false)]
    [InlineData("https://challenges.cloudflare.com/turnstile", CoreWebView2WebResourceContext.Document, false)]
    [InlineData("https://cdn.cloudflare.steamstatic.com/image.jpg", CoreWebView2WebResourceContext.Image, false)]
    [InlineData("https://al5sm.com.safe.invalid/script.js", CoreWebView2WebResourceContext.Script, false)]
    [InlineData("data:text/html,test", CoreWebView2WebResourceContext.Document, false)]
    public void AdsAreBlockedWithoutBlockingTheProviderOrVerification(string url, CoreWebView2WebResourceContext context, bool blocked) =>
        Assert.Equal(blocked, WalftechDownloadWindow.IsAdvertisement(url, context));
    [Theory]
    [InlineData("https://al5sm.com/tag.min.js", false, true)]
    [InlineData("https://al5sm.com/tag.min.js", true, false)]
    [InlineData("https://ads.omg10.com/frame", true, false)]
    [InlineData("https://unknown.invalid/frame", true, true)]
    [InlineData("https://al5sm.com.safe.invalid/frame", true, true)]
    [InlineData("http://al5sm.com/frame", true, true)]
    public void NormalSiteAdsOnlyUseTheExplicitHttpsHostList(string url, bool optIn, bool blocked) =>
        Assert.Equal(blocked, WalftechDownloadWindow.ShouldBlockResource(url, CoreWebView2WebResourceContext.Document, optIn));

    [Theory]
    [InlineData("https://walftech.com/generator.html", false, true)]
    [InlineData("https://al5sm.com/popup", false, false)]
    [InlineData("https://al5sm.com/popup", true, true)]
    [InlineData("https://unlisted.invalid/popup", true, false)]
    [InlineData("file:///C:/Windows/win.ini", true, false)]
    [InlineData("steam://run/730", true, false)]
    public void BackgroundPopupsCannotNavigateToArbitraryDestinations(string url, bool optIn, bool allowed) =>
        Assert.Equal(allowed, WalftechDownloadWindow.IsBackgroundNavigationAllowed(url, optIn));
}
