using System.IO;
using System.IO.Compression;
using System.Text;

namespace LuaToolsGui.Services;

/// <summary>Builds a verified package exclusively from the current provider download, never local caches.</summary>
public static class OpenLuaPackService
{
    public static Task<string> CreateFromDownloadAsync(string download, long appId, CancellationToken ct) => Task.Run(() =>
    {
        if (appId is <= 0 or >= 2_000_000_000) throw new ArgumentOutOfRangeException(nameof(appId));
        ct.ThrowIfCancellationRequested();
        if (!Path.GetExtension(download).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A complete Lua and manifest ZIP is required");
        string work = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "downloads", "openluapack", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        bool completed = false;
        try
        {
            using var input = File.OpenRead(download);
            if (DownloadedImportService.PackageAppId(input) != appId) throw new InvalidDataException("Package AppID mismatch");
            input.Position = 0;
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
            var luas = archive.Entries.Where(e => e.Name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (luas.Length != 1 || luas[0].Length > 8 * 1024 * 1024) throw new InvalidDataException("Ambiguous Lua package");
            string luaPath = Path.Combine(work, appId + ".lua");
            luas[0].ExtractToFile(luaPath);
            var lua = LuaFileParser.Parse(luaPath, appId);
            if (lua is null || !lua.Entries.Any(e => e.Id == appId)) throw new InvalidDataException("Missing base app");
            var depots = lua.Entries.Where(e => e.HasKey && e.Id != appId).ToArray();
            if (depots.Length == 0 || depots.Select(d => d.Id).Distinct().Count() != depots.Length
                || lua.Entries.Any(e => e.Id is <= 0 or >= 2_000_000_000)
                || depots.Any(d => d.Key!.Length != 64 || !d.Key.All(Uri.IsHexDigit)))
                throw new InvalidDataException("Missing depot keys");
            var manifests = new Dictionary<long, (string Path, ManifestInfo Info)>();
            int index = 0;
            foreach (var entry in archive.Entries.Where(e => e.Name.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase)))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid manifest size");
                // Never use the remote archive's path as an extraction path.
                string path = Path.Combine(work, $"manifest-{index++}.bin");
                entry.ExtractToFile(path);
                using (var file = File.OpenRead(path))
                {
                    if (file.ReadByte() == 'P' && file.ReadByte() == 'K')
                    {
                        file.Position = 0;
                        using var wrapped = new ZipArchive(file, ZipArchiveMode.Read);
                        if (wrapped.Entries.Count != 1 || wrapped.Entries[0].Length is <= 0 or > 64 * 1024 * 1024)
                            throw new InvalidDataException("Invalid wrapped manifest");
                        wrapped.Entries[0].ExtractToFile(path + ".raw");
                    }
                }
                if (File.Exists(path + ".raw")) File.Move(path + ".raw", path, overwrite: true);
                var info = ManifestFile.TryRead(path) ?? throw new InvalidDataException("Unreadable manifest");
                var depot = depots.SingleOrDefault(d => d.Id == info.DepotId);
                if (depot is null || info.GidManifest == 0 || info.SizeOnDisk < 0) throw new InvalidDataException("Unrelated manifest");
                string? pin = depot.ManifestId ?? depot.CommentedManifestId;
                if (pin is not null && pin != info.GidManifest.ToString()) throw new InvalidDataException("Manifest version mismatch");
                if (!ManifestFile.KeyLooksValid(path, Convert.FromHexString(depot.Key!))) throw new InvalidDataException("Manifest key mismatch");
                if (!manifests.TryAdd(info.DepotId, (path, info))) throw new InvalidDataException("Duplicate depot manifest");
            }
            if (manifests.Count != depots.Length) throw new InvalidDataException("Incomplete depot manifests");
            var text = new StringBuilder("-- OpenLuaPack: rebuilt from this request's live provider download.\n");
            foreach (var entry in lua.Entries)
                text.AppendLine(entry.HasKey ? $"addappid({entry.Id}, 1, \"{entry.Key}\")" : $"addappid({entry.Id})");
            foreach (var (id, manifest) in manifests)
                text.AppendLine($"setManifestid({id}, \"{manifest.Info.GidManifest}\", {manifest.Info.SizeOnDisk})");
            File.WriteAllText(luaPath, text.ToString(), new UTF8Encoding(false));
            string result = Path.Combine(work, appId + ".zip");
            using (var output = ZipFile.Open(result, ZipArchiveMode.Create))
            {
                output.CreateEntryFromFile(luaPath, appId + ".lua", CompressionLevel.Fastest);
                foreach (var (id, manifest) in manifests)
                {
                    ct.ThrowIfCancellationRequested();
                    output.CreateEntryFromFile(manifest.Path, $"{id}_{manifest.Info.GidManifest}.manifest", CompressionLevel.Fastest);
                }
            }
            completed = true;
            return result;
        }
        finally
        {
            // All paths are created under this operation's unique directory.
            foreach (string file in Directory.EnumerateFiles(work))
                if (!completed || !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) File.Delete(file);
            if (!completed) Directory.Delete(work);
        }
    }, ct);
}
