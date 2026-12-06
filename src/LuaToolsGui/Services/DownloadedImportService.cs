using System.IO;
using System.IO.Compression;

namespace LuaToolsGui.Services;

/// <summary>Validates downloaded game packages and deletes them only after a successful installation.</summary>
public static class DownloadedImportService
{
    internal static long? PackageAppId(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > 4096) return null;
        long total = 0;
        long? appId = null;
        foreach (var entry in archive.Entries)
        {
            if (entry.Length > 512L * 1024 * 1024 - total) return null;
            total += entry.Length;
            if (!entry.Name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) continue;
            long? id = LuaInstaller.AppIdFromFileName(entry.Name);
            if (id is null || id <= 0 || id >= 2_000_000_000 || (appId is not null && appId != id)) return null;
            appId = id;
        }
        return appId;
    }

    internal static async Task<bool> InstallDownloadedPackageAsync(string path, long appId,
        Func<string, CancellationToken, Task<bool>> install, CancellationToken ct,
        DownloadedPackagesService? savedPackages = null, string provider = "FastLua", bool keepFile = false)
    {
        // Validate the contents, not the name or Content-Type supplied by the website.
        long? packageId = await Task.Run(() =>
        {
            if (Path.GetExtension(path).Equals(".lua", StringComparison.OrdinalIgnoreCase))
            {
                // A provider's single-file download must actually declare the selected base app.
                if (LuaInstaller.AppIdFromFileName(path) != appId || new FileInfo(path).Length > 8 * 1024 * 1024) return null;
                return LuaFileParser.Parse(path, appId)?.Entries.Any(e => e.Id == appId) == true ? appId : null;
            }
            using var stream = File.OpenRead(path);
            return PackageAppId(stream);
        }, ct);
        if (packageId != appId) throw new InvalidDataException("Downloaded package AppID mismatch");
        // Preserve a validated copy before entering the install/overwrite queue, so an interrupted
        // installer or a stalled earlier game cannot lose the already downloaded package.
        var saved = savedPackages is not null ? await savedPackages.SaveValidatedAsync(path, appId, provider, ct) : null;
        bool installed = await install(path, ct);
        if (saved is not null) savedPackages!.Mark(saved, installed ? DownloadedPackagesService.PackageState.Installed : DownloadedPackagesService.PackageState.Ready);
        if (!installed) return false;
        if (keepFile) return true;

        // A completed WebView download can briefly retain its handle. Only delete after a
        // confirmed successful install; cancelled/failed imports retain the package for retry.
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { File.Delete(path); return true; }
            catch (IOException) when (attempt < 4) { await Task.Delay(200, ct); }
        }
    }

}
