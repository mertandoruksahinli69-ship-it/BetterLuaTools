// Standalone entry point to the installer-owned Inno Setup uninstaller.
// Uses Windows' built-in .NET Framework; never deletes profile or Steam files itself.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;
[assembly: AssemblyTitle("BetterLuaTools Uninstaller")]
[assembly: AssemblyProduct("BetterLuaTools")]
[assembly: AssemblyVersion("1.0.0.0")]
internal static class UninstallLauncher
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool silent = Array.IndexOf(args, "--silent") >= 0;
        bool turkish = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr";
        try
        {
            string target = null;
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\BetterLuaTools"))
            {
                string directory = key == null ? null : key.GetValue("InstallPath") as string;
                if (!string.IsNullOrWhiteSpace(directory) && Path.IsPathRooted(directory))
                {
                    string candidate = Path.Combine(Path.GetFullPath(directory), "unins000.exe");
                    if (File.Exists(candidate)) target = candidate;
                }
            }
            if (target == null)
            {
                if (!silent) MessageBox.Show(turkish
                    ? "BetterLuaTools kurulumu bulunamadı. Bu kaldırıcı, Setup ile kurulmuş uygulamayı kaldırır."
                    : "No BetterLuaTools installation was found. This uninstaller removes a Setup-installed application.",
                    "BetterLuaTools", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 1;
            }
            var start = new ProcessStartInfo(target, silent ? "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" : "")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(target),
                CreateNoWindow = silent,
            };
            using (var process = Process.Start(start))
            {
                if (process == null) throw new InvalidOperationException();
            }
            // Exit immediately so the official uninstaller can also remove this installed helper.
            return 0;
        }
        catch
        {
            if (!silent) MessageBox.Show(turkish
                ? "Kaldırıcı başlatılamadı. Windows Ayarlar > Uygulamalar üzerinden kaldırmayı deneyin."
                : "The uninstaller could not start. Try removing the app from Windows Settings > Apps.",
                "BetterLuaTools", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }
}