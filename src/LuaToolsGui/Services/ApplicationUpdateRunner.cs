using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace LuaToolsGui.Services;

/// <summary>Runs from a copy of the app, so neither the old application nor the updater locks its target.</summary>
internal static class ApplicationUpdateRunner
{
    internal static bool Launch(ApplicationUpdateService.Prepared update)
    {
        string? target = Environment.ProcessPath;
        if (target is null || Path.GetFileName(target) != "BetterLuaTools.exe") return false;
        string helper = Path.Combine(Path.GetDirectoryName(update.Path)!, "BetterLuaTools-ApplyUpdate.exe");
        try
        {
            File.Copy(target, helper, overwrite: false);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(helper)! };
            foreach (string argument in new[] { "--apply-update", Environment.ProcessId.ToString(),
                Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(), target, update.Path, update.Sha256 })
                start.ArgumentList.Add(argument);
            using var child = Process.Start(start);
            return child is not null;
        }
        catch (Exception ex) { PluginLog.Log("Start update helper: " + ex.GetType().Name); return false; }
    }

    internal static string[] InstallerArguments(string target) => ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
        "/APPUPDATE=1", "/DIR=" + Path.GetDirectoryName(target)];

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 6 || !int.TryParse(args[1], out int pid) || !long.TryParse(args[2], out long started)) return 2;
        string target = Path.GetFullPath(args[3]);
        string setup = Path.GetFullPath(args[4]);
        if (Path.GetFileName(target) != "BetterLuaTools.exe" || Path.GetFileName(setup) != AppConfig.UpdateAssetName) return 2;
        bool parentExited = false;
        try
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                if (parent.StartTime.ToUniversalTime().Ticks == started)
                {
                    if (!string.Equals(parent.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase)) return 2;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    await parent.WaitForExitAsync(timeout.Token);
                }
            }
            catch (ArgumentException) { /* the old process already exited */ }
            parentExited = true;
            await using (var stream = File.OpenRead(setup))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(args[5], StringComparison.Ordinal)) return 3;
            var start = new ProcessStartInfo(setup) { UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(setup)! };
            foreach (string argument in InstallerArguments(target)) start.ArgumentList.Add(argument);
            using var installer = Process.Start(start) ?? throw new IOException("Installer did not start");
            await installer.WaitForExitAsync();
            return installer.ExitCode;
        }
        catch (Exception ex) { PluginLog.Log("Apply application update: " + ex.GetType().Name); return 2; }
        finally
        {
            // Resume the backend after success OR failure. User profiles and Steam remain untouched.
            if (parentExited && File.Exists(target))
            {
                try { Process.Start(new ProcessStartInfo(target, "--minimized --tray-locked") {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(target)! })?.Dispose(); }
                catch (Exception ex) { PluginLog.Log("Resume plugin host: " + ex.GetType().Name); }
            }
        }
    }
}
