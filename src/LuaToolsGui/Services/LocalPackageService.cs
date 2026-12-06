using System.IO;
using System.IO.Compression;
using System.Text;
using LuaToolsGui.Services.AppInfo;

namespace LuaToolsGui.Services;

/// <summary>Builds a package from existing local depot data; manifests and keys are never invented.</summary>
public sealed class LocalPackageService(SteamService steam, LuaVault vault,
    SettingsService? settings = null, UnlockerService? unlocker = null)
{
    public sealed record Entry(string Path, bool HasDepotData);
    public bool UseOpenLuaPack => settings?.LocalAddMode == SettingsService.OpenLuaPack;

    public bool NeedsLocalEngine => unlocker is not null && (settings?.LocalAddMode == SettingsService.BetterSteamTools
        ? !unlocker.HasBetterSteamTools : !unlocker.HasCompatibleLuaBackend);

    public string? LocalEntryError => !NeedsLocalEngine ? null
        : settings?.LocalAddMode == SettingsService.BetterSteamTools
            ? Resources.Strings.LocalMode_RequiresBst : Resources.Strings.LocalMode_RequiresEngine;

    /// <summary>Creates a real AppID registration even without depot data; never fabricates manifests.</summary>
    public async Task<Entry> CreateEntryAsync(long appId, CancellationToken ct)
    {
        if (LocalEntryError is { } error) throw new InvalidOperationException(error);
        string? complete = await CreateAsync(appId, ct);
        if (complete is not null) return new Entry(complete, true);
        ct.ThrowIfCancellationRequested();
        string work = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "downloads", "local", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        string path = Path.Combine(work, $"{appId}.lua");
        try
        {
            await File.WriteAllTextAsync(path, $"-- Local AppID registration; depot data is not included.\naddappid({appId})\n",
                new UTF8Encoding(false), ct);
            return new Entry(path, false);
        }
        catch
        {
            File.Delete(path);
            Directory.Delete(work);
            throw;
        }
    }

    private string? ReadSteamMetadata(long appId, CancellationToken ct)
    {
        string? root = steam.EffectivePath;
        if (root is null) return null;
        string infoPath = Path.Combine(root, "appcache", "appinfo.vdf");
        string configPath = Path.Combine(root, "config", "config.vdf");
        if (!File.Exists(infoPath) || !File.Exists(configPath) || new FileInfo(configPath).Length > 64 * 1024 * 1024) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            // Reuse the local parser only. No donation/upload or network method is called.
            var keys = DonateKeysService.ExtractKeys(File.ReadAllText(configPath))
                .GroupBy(k => k.appid).ToDictionary(g => g.Key, g => g.First().key);
            using var info = new AppInfoFile(infoPath);
            var depots = info.ReadAppBody((int)appId)?.GetTable("depots");
            if (depots is null) return null;
            var lua = new StringBuilder($"addappid({appId})\n");
            int count = 0;
            foreach (var entry in depots.Items)
            {
                ct.ThrowIfCancellationRequested();
                if (!long.TryParse(entry.Name, out long depotId) || depotId <= 0 || entry.AsTable() is not { } depot) continue;
                string? os = depot.GetTable("config")?.GetText("oslist");
                if (!string.IsNullOrEmpty(os) && !os.Split(',').Any(value => value.Trim().Equals("windows", StringComparison.OrdinalIgnoreCase))) continue;
                if (!keys.TryGetValue(entry.Name, out string? key) || key.Length != 64 || !key.All(Uri.IsHexDigit)) return null;
                lua.AppendLine($"addappid({depotId}, 1, \"{key}\")");
                var publicManifest = depot.GetTable("manifests")?.Find("public");
                string? gid = publicManifest?.AsTable()?.GetText("gid") ?? publicManifest?.AsText();
                if (ulong.TryParse(gid, out ulong manifestId) && manifestId > 0)
                    lua.AppendLine($"setManifestid({depotId}, \"{manifestId}\", 0)");
                count++;
            }
            return count > 0 ? lua.ToString() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PluginLog.Log($"Local package metadata: {ex.GetType().Name}");
            return null;
        }
    }

    public Task<string?> CreateAsync(long appId, CancellationToken ct) => Task.Run(() =>
    {
        if (appId is <= 0 or >= 2_000_000_000) throw new ArgumentOutOfRangeException(nameof(appId));
        ct.ThrowIfCancellationRequested();
        string work = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "downloads", "local", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        string luaPath = Path.Combine(work, $"{appId}.lua");
        string zipPath = Path.Combine(work, $"{appId}.zip");
        bool created = false;
        try
        {
            IEnumerable<string> Candidates()
            {
                yield return ReadSteamMetadata(appId, ct) ?? "";
                yield return vault.ReadLiveText(appId);
                foreach (var variant in vault.GetVariants(appId).Take(32))
                    if (variant.Hash.Length == 64 && variant.Hash.All(Uri.IsHexDigit))
                        yield return vault.ReadText(appId, variant.Hash);
            }
            foreach (string text in Candidates())
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(text) || text.Length > 8 * 1024 * 1024) continue;
                File.WriteAllText(luaPath, text);
                var parsed = LuaFileParser.Parse(luaPath, appId);
                if (parsed is null || !parsed.Entries.Any(e => e.Id == appId)) continue;
                var depots = parsed.Entries.Where(e => e.Id != appId && e.HasKey).ToArray();
                if (depots.Length == 0 || depots.Any(e => e.Key!.Length != 64 || !e.Key.All(Uri.IsHexDigit))) continue;
                var manifests = new Dictionary<long, (string Path, ManifestInfo Info)>();
                foreach (var depot in depots)
                {
                    ct.ThrowIfCancellationRequested();
                    string? pin = depot.ManifestId ?? depot.CommentedManifestId;
                    foreach (string? cache in new[] { steam.DepotCacheDir, steam.LegacyDepotCacheDir })
                    {
                        if (cache is null || !Directory.Exists(cache)) continue;
                        IEnumerable<string> files = pin is not null
                            ? new[] { Path.Combine(cache, $"{depot.Id}_{pin}.manifest") }
                            : Directory.EnumerateFiles(cache, $"{depot.Id}_*.manifest").OrderByDescending(File.GetLastWriteTimeUtc);
                        foreach (string file in files)
                        {
                            var info = ManifestFile.TryRead(file);
                            if (info is not { } valid || valid.DepotId != depot.Id || valid.GidManifest == 0) continue;
                            if (pin is not null && valid.GidManifest.ToString() != pin) continue;
                            if (new FileInfo(file).Length > 64 * 1024 * 1024) continue;
                            if (!ManifestFile.KeyLooksValid(file, Convert.FromHexString(depot.Key!))) continue;
                            manifests[depot.Id] = (file, valid);
                            break;
                        }
                        if (manifests.ContainsKey(depot.Id)) break;
                    }
                }
                if (manifests.Count != depots.Length) continue;
                if (manifests.Values.Sum(m => new FileInfo(m.Path).Length) > 500L * 1024 * 1024) continue;
                var lua = new StringBuilder("-- Rebuilt from existing local depot data.\n");
                foreach (var entry in parsed.Entries)
                {
                    if (entry.HasKey)
                    {
                        if (entry.Key!.Length != 64 || !entry.Key.All(Uri.IsHexDigit)) continue;
                        lua.AppendLine($"addappid({entry.Id}, 1, \"{entry.Key}\")");
                    }
                    else lua.AppendLine($"addappid({entry.Id})");
                }
                foreach (var (depotId, manifest) in manifests)
                    lua.AppendLine($"setManifestid({depotId}, \"{manifest.Info.GidManifest}\", {manifest.Info.SizeOnDisk})");
                File.WriteAllText(luaPath, lua.ToString(), new UTF8Encoding(false));
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    zip.CreateEntryFromFile(luaPath, $"{appId}.lua", CompressionLevel.Fastest);
                    foreach (var (depotId, manifest) in manifests)
                    {
                        ct.ThrowIfCancellationRequested();
                        zip.CreateEntryFromFile(manifest.Path, $"{depotId}_{manifest.Info.GidManifest}.manifest", CompressionLevel.Fastest);
                    }
                }
                created = true;
                return zipPath;
            }
            return null;
        }
        finally
        {
            File.Delete(luaPath);
            if (!created) File.Delete(zipPath);
            if (!created) Directory.Delete(work);
        }
    }, ct);
}
