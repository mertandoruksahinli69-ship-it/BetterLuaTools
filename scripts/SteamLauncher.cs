// Compatibility starter for the existing Steam loader's fixed legacy EXE path.
// Build with Windows' .NET Framework compiler; no extra runtime download is needed on Windows 10/11.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;
[assembly: AssemblyTitle("BetterLuaTools Steam Launcher")]
[assembly: AssemblyProduct("BetterLuaTools Steam Launcher")]
[assembly: AssemblyVersion("1.0.0.0")]
internal static class SteamLauncher
{
    [STAThread]
    private static void Main()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\BetterLuaTools"))
            {
                string directory = key == null ? null : key.GetValue("InstallPath") as string;
                if (string.IsNullOrEmpty(directory)) return;
                string target = Path.Combine(directory, "BetterLuaTools.exe");
                if (!File.Exists(target)) return;
                Process.Start(new ProcessStartInfo(target, "--minimized --tray-locked")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory });
            }
        }
        catch { /* A missing or uninstalled host must never prevent Steam from opening. */ }
    }
}
