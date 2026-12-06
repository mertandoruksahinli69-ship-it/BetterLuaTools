using System.IO;
using Microsoft.Web.WebView2.Core;

namespace LuaToolsGui.Services;

/// <summary>A shared browser process and DNS tunnel, with a separate in-memory profile per request.</summary>
internal sealed class ProviderBrowserSession : IDisposable
{
    private readonly ProviderDnsProxy _proxy = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "provider-sessions", Guid.NewGuid().ToString("N"));
    private Task<CoreWebView2Environment>? _environment;
    private bool _disposed;
    private bool _browserExited;

    // Called on the WPF dispatcher. All simultaneous tabs must use identical environment options.
    internal Task<CoreWebView2Environment> EnvironmentAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_environment is null || _environment.IsFaulted || _environment.IsCanceled)
            _environment = CreateAsync();
        return _environment;
    }

    private async Task<CoreWebView2Environment> CreateAsync()
    {
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _folder,
            options: new CoreWebView2EnvironmentOptions($"--proxy-server={_proxy.Address}"));
        environment.BrowserProcessExited += (_, _) =>
        {
            _browserExited = true;
            if (_disposed) DeleteSessionFolder();
        };
        return environment;
    }

    private void DeleteSessionFolder()
    {
        // This path is created by this instance from a GUID, never from a downloaded file name.
        try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _proxy.Dispose();
        if (_browserExited) DeleteSessionFolder();
    }
}
