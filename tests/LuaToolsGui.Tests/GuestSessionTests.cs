using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LuaToolsGui.Models;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class GuestSessionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LuaTools-guest-tests", Guid.NewGuid().ToString("N"));
    private string AuthFile => Path.Combine(_directory, "auth.dat");
    private SettingsService Settings() => new(_directory);
    private AuthService Auth(SettingsService settings, HttpMessageHandler handler) => new(settings, new HttpClient(handler), AuthFile);

    private void StoreExpiredAccount()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(AuthFile, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(new StoredAuth
        {
            AccessToken = "test-access", RefreshToken = "test-refresh",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1), DisplayName = "Test account"
        }), null, DataProtectionScope.CurrentUser));
    }

    [Fact]
    public async Task GuestStartsOffline_PersistsProfileAndPreferences_WithoutCredentialsOrRequests()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        var settings = Settings();
        using (var auth = Auth(settings, handler))
        {
            Assert.False(await auth.InitializeAsync());
            auth.ContinueAsGuest();
            auth.SaveGuestName("  Test guest  ");
            settings.DnsMode = "Never";
            settings.FastFetch = false;
            await Assert.ThrowsAsync<AuthException>(() => auth.GetValidAccessTokenAsync());
        }
        using var restored = Auth(Settings(), new StubHandler(_ => throw new Exception("must not request")));
        Assert.False(await restored.InitializeAsync());
        Assert.True(restored.IsGuest);
        Assert.Equal("Test guest", restored.GuestName);
        Assert.True(Settings().ContinueAsGuest);
        Assert.Equal("Never", Settings().DnsMode);
        Assert.False(File.Exists(AuthFile));
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public void DnsOnlyPreferenceSurvivesSaving()
    {
        Settings().DnsMode = "Never";
        Assert.Equal("Never", Settings().DnsMode);
    }

    [Fact]
    public async Task ExpiredAccountRestoresLocally_WithoutNetwork()
    {
        StoreExpiredAccount();
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        using var auth = Auth(Settings(), handler);
        Assert.True(await auth.InitializeAsync());
        Assert.True(auth.IsSignedIn);
        Assert.Equal("Test account", auth.DisplayName);
        Assert.Equal(0, handler.Count);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(504)]
    public async Task ServerFailurePreservesAccount_AndThrottlesRefresh(int status)
    {
        StoreExpiredAccount();
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent("private server response") }));
        using var auth = Auth(Settings(), handler);
        await auth.InitializeAsync();
        var error = await Assert.ThrowsAsync<AuthException>(() => auth.GetValidAccessTokenAsync());
        Assert.Contains(status.ToString(), error.Message);
        Assert.DoesNotContain("private server response", error.Message);
        Assert.True(auth.IsSignedIn);
        Assert.True(File.Exists(AuthFile));
        await Assert.ThrowsAsync<AuthException>(() => auth.GetValidAccessTokenAsync());
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DnsAndTimeoutPreserveAccount(bool timeout)
    {
        StoreExpiredAccount();
        using var auth = Auth(Settings(), new StubHandler(_ => timeout
            ? Task.FromException<HttpResponseMessage>(new TaskCanceledException())
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("DNS lookup failed"))));
        await auth.InitializeAsync();
        await Assert.ThrowsAsync<AuthException>(() => auth.GetValidAccessTokenAsync());
        Assert.True(auth.IsSignedIn);
        Assert.True(File.Exists(AuthFile));
    }

    [Fact]
    public async Task RevokedAccountClearsCredentials_ButKeepsLocalProfile()
    {
        StoreExpiredAccount();
        var settings = Settings();
        settings.GuestName = "Local name";
        using var auth = Auth(settings, new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        await auth.InitializeAsync();
        await Assert.ThrowsAsync<AuthException>(() => auth.GetValidAccessTokenAsync());
        Assert.True(auth.IsGuest);
        Assert.False(File.Exists(AuthFile));
        Assert.Equal("Local name", Settings().GuestName);
    }

    [Fact]
    public async Task SuccessfulAccountLinkAndRestore_PreserveGuestProfile()
    {
        var settings = Settings();
        settings.GuestName = "Local name";
        settings.ContinueAsGuest = true;
        var handler = new StubHandler(req => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(req.RequestUri!.AbsolutePath.EndsWith("redeem")
                ? "{\"token\":\"test-magic-token\"}"
                : "{\"access_token\":\"new-access\",\"refresh_token\":\"new-refresh\",\"expires_in\":3600,\"user\":{\"email\":\"test@example.invalid\"}}")
        }));
        using (var auth = Auth(settings, handler))
        {
            await auth.SignInWithCodeAsync("ABC123");
            Assert.True(auth.IsSignedIn);
            Assert.Equal("new-access", await auth.GetValidAccessTokenAsync());
        }
        Assert.False(Settings().ContinueAsGuest);
        Assert.Equal("Local name", Settings().GuestName);
        using var restored = Auth(Settings(), new StubHandler(_ => throw new Exception("unexpected request")));
        Assert.True(await restored.InitializeAsync());
        restored.SignOut();
        Assert.True(restored.IsGuest);
        Assert.Equal("Local name", restored.GuestName);
    }

    [Fact]
    public async Task ChoosingGuestDuringRefresh_CannotResurrectAccount()
    {
        StoreExpiredAccount();
        var completion = new TaskCompletionSource<HttpResponseMessage>();
        using var auth = Auth(Settings(), new StubHandler(_ => completion.Task));
        await auth.InitializeAsync();
        var refresh = auth.GetValidAccessTokenAsync();
        auth.ContinueAsGuest();
        completion.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
            "{\"access_token\":\"new-access\",\"refresh_token\":\"new-refresh\",\"expires_in\":3600}") });
        await Assert.ThrowsAsync<AuthException>(() => refresh);
        Assert.True(auth.IsGuest);
        Assert.False(File.Exists(AuthFile));
    }

    [Fact]
    public async Task InvalidServerSessionCannotGrantAccess()
    {
        using var auth = Auth(Settings(), new StubHandler(req => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(req.RequestUri!.AbsolutePath.EndsWith("redeem") ? "{\"token\":\"test\"}" : "{}")
        })));
        await Assert.ThrowsAsync<AuthException>(() => auth.SignInWithCodeAsync("ABC123"));
        Assert.True(auth.IsGuest);
        await Assert.ThrowsAsync<AuthException>(() => auth.GetValidAccessTokenAsync());
    }

    [Fact]
    public void FlowStateErrorHasActionableMessage()
    {
        Assert.Equal(LuaToolsGui.Resources.Strings.Auth_Err_Flow,
            AuthService.FriendlyError(new AuthException("Error creating flow state")));
    }

    [Fact]
    public async Task GuestWithPersonalHubcapKeyChecksSources_WithoutLuaToolsRequests()
    {
        var settings = Settings();
        settings.HubcapApiKey = "smm_" + new string('a', 96); // fake key used only by the stub
        using var auth = Auth(settings, new StubHandler(_ => throw new Exception("unexpected auth")));
        var apiHandler = new StubHandler(_ => throw new HttpRequestException("LuaTools unavailable"));
        using var apiHttp = new HttpClient(apiHandler) { BaseAddress = new Uri("https://lua.tools") };
        var api = new LuaToolsApiClient(auth, null!, null!, apiHttp);
        var hubHandler = new StubHandler(req => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(req.RequestUri!.AbsolutePath.Contains("status")
                ? "{\"manifest_file_exists\":true}"
                : "{\"daily_usage\":2,\"daily_limit\":10,\"can_make_requests\":true}")
        }));
        using var hubHttp = new HttpClient(hubHandler) { BaseAddress = new Uri("https://hubcapmanifest.com") };
        var hubcap = new HubcapService(hubHttp);
        var vm = new DownloadViewModel(api, hubcap, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!)
        { Details = new GameDetails { AppId = 620, Name = "Test game", Type = "game" } };

        await vm.FetchCommand.ExecuteAsync(null);

        Assert.True(auth.IsGuest);
        Assert.Null(vm.Error);
        var source = Assert.Single(vm.Sources);
        Assert.True(source.NeedsKey);
        Assert.True(source.CanDownload);
        Assert.Equal(0, apiHandler.Count);
        Assert.Equal(2, hubHandler.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(504)]
    public async Task HubcapDownloadEnforcesServerDenials(int status)
    {
        using var client = new HttpClient(new StubHandler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))))
            { BaseAddress = new Uri("https://hubcapmanifest.com") };
        var hubcap = new HubcapService(client);
        var error = await Assert.ThrowsAsync<ApiException>(() => hubcap.DownloadManifestAsync("620", "test-key", null));
        Assert.Equal((HttpStatusCode)status, error.Status);
        Assert.DoesNotContain("test-key", error.Message);
    }

    [Theory]
    [InlineData("620", "620")]
    [InlineData("730", "730")]
    [InlineData("https://steamdb.info/app/620/depots/", "620")]
    [InlineData("https://steamdb.info/depot/620/", null)]
    [InlineData("https://example.com/app/620/", null)]
    [InlineData("0", null)]
    public void AppIdsAndSteamDbLinksAreResolved(string input, string? expected) =>
        Assert.Equal(expected, DownloadViewModel.ExtractAppId(input));

    [Fact]
    public void WalftechUrlUsesTheRequestedAppId() =>
        Assert.Equal("https://walftech.com/generator.html?appid=620", DownloadViewModel.WalftechUrl(620));

    [Theory]
    [InlineData("730", 730)]
    [InlineData("https://steamdb.info/app/620/", 620)]
    public async Task WalftechDoesNotWaitForGameMetadataOrProtectedSources(string input, long expected)
    {
        var settings = Settings();
        using var auth = Auth(settings, new StubHandler(_ => throw new Exception("unexpected auth")));
        var vm = new DownloadViewModel(null!, null!, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!);
        long? requested = null;
        vm.RequestWalftechDownload = id => { requested = id; return Task.CompletedTask; };
        vm.SearchText = input;
        Assert.Null(vm.Details);
        Assert.True(vm.HasWalftechSelection);
        await vm.OpenWalftechCommand.ExecuteAsync(null);
        Assert.Equal(expected, requested);
        Assert.False(vm.IsWalftechBusy);
        vm.SearchText = "";
        Assert.False(vm.HasWalftechSelection);
    }

    [Theory]
    [InlineData("730", 730)]
    [InlineData("https://steamdb.info/app/620/", 620)]
    public async Task LocalButtonUsesSelectedAppIdWithoutMetadataOrWalftech(string input, long expected)
    {
        var settings = Settings();
        using var auth = Auth(settings, new StubHandler(_ => throw new Exception("unexpected auth")));
        var vm = new DownloadViewModel(null!, null!, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long? requested = null;
        vm.RequestWalftechDownload = _ => throw new Exception("must not request Walftech");
        vm.RequestLocalAdd = id => { requested = id; return release.Task; };
        vm.SearchText = input;
        var operation = vm.AddLocalCommand.ExecuteAsync(null);
        Assert.Equal(expected, requested);
        Assert.True(vm.IsLocalBusy);
        Assert.False(vm.AddLocalCommand.CanExecute(null));
        Assert.False(vm.OpenWalftechCommand.CanExecute(null));
        release.SetResult();
        await operation;
        Assert.False(vm.IsLocalBusy);
        Assert.True(vm.AddLocalCommand.CanExecute(null));
        Assert.True(vm.OpenWalftechCommand.CanExecute(null));
        Assert.Null(vm.Details);
    }

    [Fact]
    public async Task LocalButtonWithoutAppIdDoesNotCreateAFile()
    {
        var settings = Settings();
        using var auth = Auth(settings, new StubHandler(_ => throw new Exception("unexpected auth")));
        var vm = new DownloadViewModel(null!, null!, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!);
        vm.RequestLocalAdd = _ => throw new Exception("must not be called");
        await vm.AddLocalCommand.ExecuteAsync(null);
        Assert.Equal(LuaToolsGui.Resources.Strings.Guest_AppIdRequired, vm.Error);
        Assert.False(vm.IsLocalBusy);
    }

    [Fact]
    public async Task NormalAddUsesLuaToolsSourceCheckingAndKeepsProviderActionsSeparate()
    {
        var settings = Settings();
        settings.FastFetch = false;
        using var auth = Auth(settings, new StubHandler(_ => throw new Exception("unexpected auth")));
        auth.ContinueAsGuest();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(request =>
        {
            Assert.Equal(AppConfig.ManifestBackendUrl + "/check_apis?appid=620", request.RequestUri!.ToString());
            entered.SetResult();
            return response.Task;
        });
        var api = new LuaToolsApiClient(auth, null!, null!, new HttpClient(handler));
        var vm = new DownloadViewModel(api, null!, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!)
        { Details = new GameDetails { AppId = 620, Name = "Portal 2" } };
        vm.RequestWalftechDownload = _ => throw new Exception("wrong provider");
        vm.RequestLocalAdd = _ => throw new Exception("wrong local mode");
        var operation = vm.AddNormalCommand.ExecuteAsync(null);
        await entered.Task;
        Assert.True(vm.IsNormalBusy);
        Assert.False(vm.AddNormalCommand.CanExecute(null));
        Assert.False(vm.AddLocalCommand.CanExecute(null));
        Assert.False(vm.OpenWalftechCommand.CanExecute(null));
        response.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Ryuu\":\"available\"}") });
        await operation;
        Assert.True(vm.HasSources);
        Assert.Contains(vm.Sources, s => s.Name == "Ryuu" && s.CanDownload);
        Assert.Null(vm.Error);
        Assert.False(vm.IsNormalBusy);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task NormalAddRequiresAValidAppId()
    {
        var settings = Settings();
        using var auth = Auth(settings, new StubHandler(_ => throw new Exception("unexpected request")));
        var vm = new DownloadViewModel(null!, null!, settings, auth,
            null!, null!, null!, null!, null!, null!, null!, null!, null!);
        await vm.AddNormalCommand.ExecuteAsync(null);
        Assert.Equal(LuaToolsGui.Resources.Strings.Guest_AppIdRequired, vm.Error);
        Assert.False(vm.IsNormalBusy);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return send(request);
        }
    }
}
