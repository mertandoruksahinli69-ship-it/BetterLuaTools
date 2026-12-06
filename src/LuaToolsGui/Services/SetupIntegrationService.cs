using System.IO;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging.Abstractions;

namespace LuaToolsGui.Services;

/// <summary>Offline setup of the verified native engine and Steam frontend, without starting WPF.</summary>
public sealed class SetupIntegrationService(SteamService steam, SettingsService settings, CacheService cache,
    UnlockerService unlocker, PluginInstallerService plugin, SteamStartupService startup)
{
    public sealed record Result(int Code, string Message);

    public async Task<Result> InstallAsync(bool verifyStartup = true, bool updateExisting = false)
    {
        if (!steam.IsValid || steam.EffectivePath is not { } root)
            return new(20, "Steam was not found. Install Steam, then install the integrations from BetterLuaTools.");
        if (PluginInstallerService.ReadMachine(SteamService.SteamExePathFor(root)) != Machine.Amd64)
            return new(2, "The bundled integrations require 64-bit Steam.");
        string probe = Path.Combine(root, ".betterluatools-write-" + Guid.NewGuid().ToString("N"));
        try { using (File.Create(probe)) { } File.Delete(probe); }
        catch (UnauthorizedAccessException) { return new(5, "Administrator permission is required to write to the Steam directory."); }

        bool wasRunning = steam.IsSelectedSteamRunning();
        string? previousMode = settings.SelectedMode;
        bool installNative = !updateExisting || previousMode is "Bst" or "Ost";
        bool installPlugin = !updateExisting || plugin.IsInstalledLocally();
        if (!installNative && !installPlugin)
            return new(0, "Application updated. Existing integration selections preserved.");
        string? previousVersion = cache.OpenSteamToolsInstalledVersion;
        string? previousDigest = cache.OpenSteamToolsInstalledZipDigest;
        var previous = new Dictionary<string, byte[]?>();
        void Restore()
        {
            foreach (var (path, bytes) in previous)
                if (bytes is null) File.Delete(path); else File.WriteAllBytes(path, bytes);
            settings.SelectedMode = previousMode;
            cache.OpenSteamToolsInstalledVersion = previousVersion;
            cache.OpenSteamToolsInstalledZipDigest = previousDigest;
        }
        Result result;
        try
        {
            await Task.Run(steam.StopSteam);
            if (steam.IsSelectedSteamRunning()) throw new IOException("Close Steam before installing integrations.");
            foreach (string name in UnlockerService.OpenSteamToolHashes.Keys.Concat(new[] { "opensteamtool.toml", "winmm.dll", "winmm_real.dll" }))
            {
                string path = Path.Combine(root, name);
                if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Redirected integration file: " + name);
                previous[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            bool compatibleFork = unlocker.RequiresCompatibilityBackend || (updateExisting && previousMode == "Bst");
            if (installNative)
            {
                var engine = compatibleFork ? await unlocker.InstallBundledAsync() : await unlocker.InstallBundledOpenSteamToolAsync();
                if (!engine.Success) throw new IOException(engine.Error);
            }
            if (installPlugin)
            {
                var installed = await plugin.InstallBundledAsync();
                if (!installed.ok) throw new IOException(installed.error);
            }
            result = new(0, updateExisting ? "Installed integrations updated and verified; existing selections preserved."
                : (compatibleFork ? "Compatible BetterSteamTools " + UnlockerService.BundledVersion
                : "OpenSteamTool " + UnlockerService.OpenSteamToolBundledVersion) + " and BetterPlugin v2.2 installed and verified.");
        }
        catch (Exception error)
        {
            var rollbackErrors = new List<string>();
            foreach (var (path, bytes) in previous)
                try { if (bytes is null) File.Delete(path); else File.WriteAllBytes(path, bytes); }
                catch (Exception rollback) { rollbackErrors.Add(Path.GetFileName(path) + ": " + rollback.GetType().Name); }
            settings.SelectedMode = previousMode;
            cache.OpenSteamToolsInstalledVersion = previousVersion;
            cache.OpenSteamToolsInstalledZipDigest = previousDigest;
            result = new(2, error.Message + (rollbackErrors.Count == 0 ? "" : " Rollback: " + string.Join(", ", rollbackErrors)));
        }
        if (verifyStartup && (wasRunning || (!updateExisting && result.Code == 0)))
        {
            var started = await startup.StartAsync();
            if (!started.Started && result.Code == 0 && installNative)
            {
                // A published upstream release can lag the installed Steam build. Use the
                // independently pinned compatible fork, then verify the real window again.
                await Task.Run(steam.StopSteam);
                var fallback = await unlocker.InstallBundledAsync();
                if (fallback.Success) started = await startup.StartAsync();
                if (fallback.Success && started.Started)
                    result = new(0, "BetterPlugin v2.2 installed. OpenSteamTool 1.4.8 was incompatible; verified BetterSteamTools " + UnlockerService.BundledVersion + " is active.");
                else
                {
                    await Task.Run(steam.StopSteam);
                    try { Restore(); } catch (Exception error) { PluginLog.Log("Setup rollback: " + error.GetType().Name); }
                    await startup.StartAsync();
                    result = new(3, "Native integration could not start Steam. Previous files restored. " + (started.Error ?? fallback.Error));
                }
            }
            else if (!started.Started && result.Code == 0)
                result = new(3, started.Error ?? "Steam could not be restarted after the plugin update.");
        }
        return result;
    }

    public static async Task<int> RunAsync(bool removePlugin, bool updateExisting = false)
    {
        Result result;
        try
        {
            var settings = new SettingsService();
            var cache = new CacheService();
            var steam = new SteamService(settings);
            var proxy = new GithubProxy();
            var startup = new SteamStartupService(steam, settings);
            var injector = new CefInjectorService(steam, NullLogger<CefInjectorService>.Instance);
            var plugin = new PluginInstallerService(steam, injector, startup);
            if (removePlugin)
            {
                var removed = await plugin.UninstallAsync();
                result = new(removed.ok ? 0 : 2, removed.error ?? "Steam plugin removed. Native engine and game data preserved.");
            }
            else result = await new SetupIntegrationService(steam, settings, cache,
                new UnlockerService(steam, settings, cache, proxy), plugin, startup).InstallAsync(updateExisting: updateExisting);
        }
        catch (Exception error) { result = new(2, error.Message); }
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LuaToolsGui");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "setup-integration.log"), $"Code={result.Code}\n{result.Message}\n");
        return result.Code;
    }
}
