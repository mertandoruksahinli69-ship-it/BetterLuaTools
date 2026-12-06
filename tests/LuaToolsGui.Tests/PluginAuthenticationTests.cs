using System.IO;
using System.Net;
using System.Net.Http;
using LuaToolsGui.Services;
using LuaToolsGui.Services.Downloads;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class PluginAuthenticationTests
{
    [Fact]
    public async Task GuestStandardDownloadRequestsSignInBeforeCreatingAJob()
    {
        string directory = Path.Combine(Path.GetTempPath(), "LuaTools-plugin-auth-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(directory);
            using var auth = new AuthService(settings, new HttpClient(), Path.Combine(directory, "auth.dat"));
            auth.ContinueAsGuest();
            // No queue or job factory: a guest must stop before either is used.
            var service = new PluginAddService(null!, null!, settings, auth, null!, null!);
            int prompts = 0;
            service.RequestSignIn = () => { prompts++; return Task.CompletedTask; };
            var state = new PluginAddService.AddState { AppId = 620 };
            var row = new PluginAddService.SourceRow { Name = "Luie", Status = "available" };

            await service.DownloadAsync(620, state, row);

            Assert.Equal(Resources.Strings.Add_SignIn_Download, state.Error);
            Assert.True(state.InstallFailed);
            Assert.Null(state.InstallStatus);
            Assert.False(state.Busy);
            Assert.False(row.Downloading);
            Assert.False(row.Indeterminate);
            Assert.Equal(1, prompts);
            Assert.True(auth.IsGuest);
            Assert.False(File.Exists(Path.Combine(directory, "auth.dat")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task SignInNavigationFailureDoesNotReplaceTheActionableError()
    {
        string directory = Path.Combine(Path.GetTempPath(), "LuaTools-plugin-auth-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(directory);
            using var auth = new AuthService(settings, new HttpClient(), Path.Combine(directory, "auth.dat"));
            var service = new PluginAddService(null!, null!, settings, auth, null!, null!)
            { RequestSignIn = () => throw new InvalidOperationException("UI not ready") };
            var state = new PluginAddService.AddState { AppId = 620 };
            var row = new PluginAddService.SourceRow { Name = "Ryuu", Status = "available" };
            await service.DownloadAsync(620, state, row);
            Assert.Equal(Resources.Strings.Add_SignIn_Download, state.Error);
            Assert.True(state.InstallFailed);
            Assert.False(state.Busy);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void QueuePreservesSignInAndExpiredSessionErrors()
    {
        Assert.Equal(Resources.Strings.Auth_Err_NotSignedIn,
            DownloadQueue.FailureMessage(new AuthException(Resources.Strings.Auth_Err_NotSignedIn)));
        Assert.Equal(Resources.Strings.Api_Err_SessionExpired,
            DownloadQueue.FailureMessage(new AuthException(Resources.Strings.Api_Err_SessionExpired, HttpStatusCode.Unauthorized)));
    }

    [Fact]
    public void QueueSanitizesAuthServerFailuresAndUnexpectedErrors()
    {
        Assert.Equal(string.Format(Resources.Strings.Auth_Err_Server, 504),
            DownloadQueue.FailureMessage(new AuthException("private server body", HttpStatusCode.GatewayTimeout)));
        Assert.Equal(Resources.Strings.Add_Err_Download,
            DownloadQueue.FailureMessage(new InvalidOperationException("private implementation detail")));
    }
}
