using System.IO;
using LuaToolsGui.Services;
using Strings = LuaToolsGui.Resources.Strings;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class WebViewRuntimeTests
{
    [Fact]
    public async Task ExistingRuntimeSkipsInstallationEvenOffline()
    {
        int calls = 0;
        var service = new WebViewRuntimeService(() => true, () => { calls++; return Task.FromResult(0); }, () => true);
        Assert.True(await service.EnsureAsync(_ => throw new Exception("Unexpected status"), CancellationToken.None));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task OfflineMissingRuntimeDoesNotStartAnInstaller()
    {
        int calls = 0;
        string status = "";
        var service = new WebViewRuntimeService(() => false, () => { calls++; return Task.FromResult(0); }, () => true);
        Assert.False(await service.EnsureAsync(text => status = text, CancellationToken.None));
        Assert.Equal(Strings.Connection_Offline, status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task MissingRuntimeInstallsAndVerifiesBeforeContinuing()
    {
        bool available = false;
        var messages = new List<string>();
        var service = new WebViewRuntimeService(() => available, () => { available = true; return Task.FromResult(0); }, () => false);
        Assert.True(await service.EnsureAsync(messages.Add, CancellationToken.None));
        Assert.Equal(new[] { Strings.Walftech_RuntimeInstalling }, messages);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3010)]
    public async Task ExitCodeAloneNeverClaimsThatTheRuntimeIsInstalled(int code)
    {
        string status = "";
        var service = new WebViewRuntimeService(() => false, () => Task.FromResult(code), () => false);
        Assert.False(await service.EnsureAsync(text => status = text, CancellationToken.None));
        Assert.Equal(Strings.Walftech_RuntimeRequired, status);
    }

    [Fact]
    public async Task FailureDoesNotExposeExceptionDetailsAndCanBeRetried()
    {
        bool available = false;
        int calls = 0;
        string status = "";
        var service = new WebViewRuntimeService(() => available, () =>
        {
            if (++calls == 1) throw new IOException("private-path-or-token");
            available = true;
            return Task.FromResult(0);
        }, () => false);
        Assert.False(await service.EnsureAsync(text => status = text, CancellationToken.None));
        Assert.Equal(Strings.Walftech_RuntimeRequired, status);
        Assert.DoesNotContain("private-path-or-token", status);
        Assert.True(await service.EnsureAsync(_ => { }, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellationStopsTheRequestWhileOtherConsumersShareTheInstaller()
    {
        bool available = false;
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new WebViewRuntimeService(() => available, async () =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task;
            available = true;
            return 0;
        }, () => false);
        using var cancel = new CancellationTokenSource();
        var first = service.EnsureAsync(_ => { }, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.EnsureAsync(_ => { }, CancellationToken.None);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AlreadyCancelledRequestDoesNotInstallAnything()
    {
        int calls = 0;
        var service = new WebViewRuntimeService(() => false, () => { calls++; return Task.FromResult(0); }, () => false);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnsureAsync(_ => { }, cancel.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task EmbeddedMicrosoftBootstrapperIsPinnedAndTamperingIsRejected()
    {
        string path = Path.Combine(Path.GetTempPath(), "WebView2-bootstrapper-test-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            await WebViewRuntimeService.WriteBootstrapperAsync(path, CancellationToken.None);
            Assert.True(WebViewRuntimeService.IsVerifiedBootstrapper(path));
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write)) stream.WriteByte(0);
            Assert.False(WebViewRuntimeService.IsVerifiedBootstrapper(path));
        }
        finally { File.Delete(path); }
    }
}