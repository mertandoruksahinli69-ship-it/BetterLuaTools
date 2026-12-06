using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class ApplicationUpdateTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "BetterLuaTools-update-tests", Guid.NewGuid().ToString("N"));
    private static readonly byte[] Payload = "verified fixture installer bytes"u8.ToArray();
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Payload));
    private static string Release(string tag = "v1.1.4", string? url = null, string? digest = null,
        bool draft = false, bool prerelease = false) => JsonSerializer.Serialize(new {
            tag_name = tag, draft, prerelease, assets = new[] { new {
                name = AppConfig.UpdateAssetName, size = Payload.Length,
                browser_download_url = url ?? $"https://github.com/{AppConfig.UpdateRepository}/releases/download/{tag}/{AppConfig.UpdateAssetName}",
                digest = digest ?? "sha256:" + Digest
            }}
        });

    [Theory]
    [InlineData("v1.1.4", "1.1.3-guest.17", true)]
    [InlineData("v1.1.4", "1.1.4", false)]
    [InlineData("v1.1.3", "1.1.4", false)]
    [InlineData("v1.1.4", "1.1.4-guest.18", true)]
    [InlineData("v1.10.0", "1.9.9", true)]
    [InlineData("v1.1.40", "1.1.4", true)]
    [InlineData("v1.1.4-beta.1", "1.1.3", false)]
    [InlineData("v1.1.4/evil", "1.1.3", false)]
    public void StableChannelComparesVersionsNumericallyAndNeverDowngrades(string next, string current, bool expected) =>
        Assert.Equal(expected, ApplicationUpdateService.IsNewer(next, current));

    [Theory]
    [InlineData("https://github.com/madoiscool/LuaTools/releases/download/v1.1.4/BetterLuaTools-Setup-x64.exe")]
    [InlineData("https://github.com.evil.invalid/release.exe")]
    [InlineData("http://github.com/mertandoruksahinli69-ship-it/BetterLuaTools/releases/download/v1.1.4/BetterLuaTools-Setup-x64.exe")]
    [InlineData("file:///C:/untrusted.exe")]
    public void AnUpstreamOrForeignAssetCannotBecomeAnApplicationUpdate(string url) =>
        Assert.Throws<InvalidDataException>(() => ApplicationUpdateService.ParseRelease(Release(url: url), "1.1.3"));

    [Theory]
    [InlineData("sha256:bad")]
    [InlineData("")]
    [InlineData("md5:0123456789abcdef0123456789abcdef")]
    public void EveryUpdateRequiresAGitHubSha256Digest(string digest) =>
        Assert.Throws<InvalidDataException>(() => ApplicationUpdateService.ParseRelease(Release(digest: digest), "1.1.3"));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DraftAndPrereleasePackagesAreNotInstalled(bool draft, bool prerelease) =>
        Assert.Null(ApplicationUpdateService.ParseRelease(Release(draft: draft, prerelease: prerelease), "1.1.3"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckAndStageUseOnlyOwnGitHubAndRejectTamperedBytes(bool tampered)
    {
        var urls = new List<string>();
        using var service = new ApplicationUpdateService(new HttpClient(new Handler(request =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            return request.RequestUri.AbsoluteUri == AppConfig.UpdateApiUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Release()) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered ? new byte[Payload.Length] : Payload) };
        })), _directory, "1.1.3-guest.17");
        await service.CheckAsync();
        Assert.NotNull(service.State.Available);
        var prepared = await service.PrepareAsync();
        Assert.False(service.State.Busy);
        Assert.Equal(2, urls.Count);
        Assert.Equal(AppConfig.UpdateApiUrl, urls[0]);
        Assert.StartsWith($"https://github.com/{AppConfig.UpdateRepository}/releases/download/", urls[1]);
        if (tampered)
        {
            Assert.Null(prepared);
            Assert.Empty(Directory.GetFiles(_directory, "*.exe", SearchOption.AllDirectories));
        }
        else
        {
            Assert.NotNull(prepared);
            Assert.Equal(Payload, File.ReadAllBytes(prepared.Path));
            Assert.Equal(Digest, prepared.Sha256);
        }
        Assert.Empty(Directory.GetFiles(_directory, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MissingReleaseAndNetworkErrorsDoNotBreakThePluginHost()
    {
        using var service = new ApplicationUpdateService(new HttpClient(new Handler(_ => new(HttpStatusCode.NotFound))), _directory, "1.1.4");
        await service.CheckAsync();
        Assert.Null(service.State.Available);
        Assert.False(service.State.Busy);
        Assert.Null(await service.PrepareAsync());
    }

    [Theory]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, true, true, true, false)]
    public void ClosingAPluginWindowKeepsTheBackendAliveButExplicitExitStillWorks(
        bool exit, bool plugin, bool tray, bool locked, bool keep) =>
        Assert.Equal(keep, MainWindow.KeepBackendOnClose(exit, plugin, tray, locked));

    [Fact]
    public void UpdateInstallerUsesTheProfilePreservingApplicationOnlyMode()
    {
        var args = ApplicationUpdateRunner.InstallerArguments(@"C:\Users\Test User\Programs\BetterLuaTools\BetterLuaTools.exe");
        Assert.Contains("/APPUPDATE=1", args);
        Assert.Contains("/DIR=C:\\Users\\Test User\\Programs\\BetterLuaTools", args);
        Assert.Contains("/NORESTART", args);
        Assert.DoesNotContain(args, arg => arg.Contains("reset", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(response(request));
    }
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
