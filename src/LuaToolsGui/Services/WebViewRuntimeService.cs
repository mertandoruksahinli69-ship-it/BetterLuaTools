using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Web.WebView2.Core;
using Strings = LuaToolsGui.Resources.Strings;

namespace LuaToolsGui.Services;

/// <summary>Installs Microsoft's per-user Evergreen runtime only when a web feature needs it.
/// The verified bootstrapper is embedded, so the portable EXE needs no companion files.</summary>
public sealed class WebViewRuntimeService
{
    internal const string BootstrapperSha256 = "C90F9CDCEC5E1997E581127DD1CB4526C239551908E9ADBFE63AD14671BDCC94";
    private readonly object _gate = new();
    private readonly Func<bool> _available;
    private readonly Func<Task<int>> _install;
    private readonly Func<bool> _offline;
    private Task<bool>? _attempt;

    public WebViewRuntimeService() : this(IsAvailable, InstallEmbeddedAsync, () => Program.OfflineMode) { }

    internal WebViewRuntimeService(Func<bool> available, Func<Task<int>> install, Func<bool> offline)
    {
        _available = available;
        _install = install;
        _offline = offline;
    }

    internal static bool IsAvailable()
    {
        try { return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (WebView2RuntimeNotFoundException) { return false; }
    }

    public async Task<bool> EnsureAsync(Action<string> report, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_available()) return true;
        if (_offline()) { report(Strings.Connection_Offline); return false; }
        report(Strings.Walftech_RuntimeInstalling);
        Task<bool> attempt;
        lock (_gate)
        {
            if (_attempt is null || _attempt.IsCompleted) _attempt = InstallAndVerifyAsync();
            attempt = _attempt;
        }
        // Cancelling a game request stops its wait, without terminating a shared system installer.
        bool installed = await attempt.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!installed) report(Strings.Walftech_RuntimeRequired);
        return installed;
    }

    private async Task<bool> InstallAndVerifyAsync()
    {
        try
        {
            int code = await Task.Run(_install).ConfigureAwait(false);
            PluginLog.Log($"WebView2 runtime installer exit: {code}");
            for (int retry = 0; retry < 5; retry++)
            {
                if (_available()) return true;
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { PluginLog.Log($"WebView2 runtime installation: {ex.GetType().Name}"); }
        return false;
    }

    internal static bool IsVerifiedBootstrapper(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)) == BootstrapperSha256;
    }

    internal static async Task WriteBootstrapperAsync(string path, CancellationToken cancellationToken)
    {
        await using var source = typeof(WebViewRuntimeService).Assembly.GetManifestResourceStream(
            "LuaToolsGui.Resources.WebView2Bootstrapper.exe") ?? throw new InvalidDataException("Missing WebView2 bootstrapper");
        await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous))
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        if (!IsVerifiedBootstrapper(path)) throw new InvalidDataException("WebView2 bootstrapper hash mismatch");
    }

    private static async Task<int> InstallEmbeddedAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "runtime", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "MicrosoftEdgeWebview2Setup.exe");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await WriteBootstrapperAsync(path, deadline.Token).ConfigureAwait(false);
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = directory,
            };
            start.ArgumentList.Add("/silent");
            start.ArgumentList.Add("/install");
            using var installer = Process.Start(start) ?? throw new InvalidOperationException("WebView2 installer did not start");
            await installer.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return installer.ExitCode;
        }
        finally
        {
            try { File.Delete(path); Directory.Delete(directory); } catch { /* an installer still exiting may hold its file */ }
        }
    }
}