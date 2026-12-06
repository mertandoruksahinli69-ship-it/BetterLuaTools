using System.Diagnostics;
using System.IO;

namespace LuaToolsGui.Services;

/// <summary>Verifies app-launched Steam windows; retries once with GPU compatibility.
/// Never removes loader DLLs, Lua files, manifests or account/cache data.</summary>
public sealed class SteamStartupService
{
    public sealed record Result(bool Started, bool CompatibilityUsed, string? Error = null);
    internal readonly record struct Health(bool ClientRunning, bool UiRunning, bool WindowReady);
    private readonly SteamService _steam;
    private readonly SettingsService _settings;
    private readonly object _gate = new();
    private Task<Result>? _active;
    internal Func<bool> Launch { get; set; }
    internal Func<bool> LaunchCompatible { get; set; }
    internal Func<Task> Stop { get; set; }
    internal Func<Health> Probe { get; set; }
    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
    internal TimeSpan StableFor { get; set; } = TimeSpan.FromSeconds(5);
    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    public SteamStartupService(SteamService steam, SettingsService settings)
    {
        _steam = steam;
        _settings = settings;
        Launch = steam.StartSteam;
        LaunchCompatible = steam.StartSteamCompatible;
        Stop = () => Task.Run(steam.StopSteam);
        Probe = Inspect;
    }

    public Task<Result> StartAsync(bool restart = false, bool compatibility = false,
        Action<string>? report = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            // Repeated restart requests share a launch rather than stopping a newly-started client.
            if (_active is { IsCompleted: false }) return _active.WaitAsync(ct);
            _active = RunAsync(restart, compatibility, report, ct);
            return _active;
        }
    }

    private async Task<Result> RunAsync(bool restart, bool compatibility, Action<string>? report, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!_steam.IsValid) return new(false, false, Resources.Strings.Err_SteamNotFound);
            if (restart) await Stop();
            compatibility |= _settings.SteamCompatibilityMode;
            report?.Invoke(Resources.Strings.Steam_Checking);
            if (!(compatibility ? LaunchCompatible() : Launch()))
                return new(false, compatibility, Resources.Strings.Steam_StartupFailed);
            var health = await WaitForWindowAsync(ct);
            if (health.WindowReady)
            {
                if (compatibility) _settings.SteamCompatibilityMode = true;
                return new(true, compatibility);
            }
            // A running bootstrapper without CEF can be updating Steam. Do not interrupt it.
            if (health.ClientRunning && !health.UiRunning)
                return new(false, compatibility, Resources.Strings.Steam_StillStarting);
            if (!health.ClientRunning)
                return new(false, compatibility, Resources.Strings.Steam_StartupFailed);
            if (compatibility || !_settings.AutoSteamRecovery)
                return new(false, compatibility, Resources.Strings.Steam_StartupFailed);
            report?.Invoke(Resources.Strings.Steam_CompatibleRetry);
            await Stop();
            ct.ThrowIfCancellationRequested();
            if (!LaunchCompatible()) return new(false, true, Resources.Strings.Steam_StartupFailed);
            health = await WaitForWindowAsync(ct);
            if (health.WindowReady)
            {
                _settings.SteamCompatibilityMode = true;
                return new(true, true);
            }
            return new(false, true, Resources.Strings.Steam_StartupFailed);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            PluginLog.Log($"Steam startup verification: {ex.GetType().Name}");
            return new(false, compatibility, Resources.Strings.Steam_StartupFailed);
        }
    }

    private async Task<Health> WaitForWindowAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? readySince = null;
        bool seenUi = false;
        Health last = default;
        while (clock.Elapsed < Timeout)
        {
            ct.ThrowIfCancellationRequested();
            last = await Task.Run(Probe, ct);
            seenUi |= last.UiRunning;
            if (last.WindowReady)
            {
                readySince ??= clock.Elapsed;
                if (clock.Elapsed - readySince.Value >= StableFor) return last;
            }
            else readySince = null;
            await Task.Delay(PollInterval, ct);
        }
        return new(last.ClientRunning, seenUi, false);
    }

    private Health Inspect()
    {
        string? root = _steam.EffectivePath;
        if (root is null) return default;
        bool client = false, ui = false, ready = false;
        foreach (string name in new[] { "steam", "steamwebhelper" })
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                string? exe = process.MainModule?.FileName;
                if (exe is null || !Path.GetFullPath(exe).StartsWith(
                    Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)) continue;
                client |= name == "steam";
                ui |= name == "steamwebhelper";
                // Updater and native-loader warning windows belong to steam.exe. Only CEF's
                // actual UI window can prove the client completed its window startup.
                ready |= name == "steamwebhelper" && process.MainWindowHandle != IntPtr.Zero && process.Responding;
            }
            catch { /* exited or inaccessible; never infer a healthy window */ }
            finally { process.Dispose(); }
        }
        return new(client, ui, client && ready);
    }
}
