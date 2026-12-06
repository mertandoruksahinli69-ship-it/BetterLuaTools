using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace LuaToolsGui.Services;

/// <summary>Durable, validated game packages. Never reads or modifies authentication/profile storage.</summary>
public sealed class DownloadedPackagesService
{
    public enum PackageState { Ready, Installed, Installing, Invalid }
    public sealed record Package(string Id, long AppId, string Source, string Extension, string Sha256,
        long Length, DateTimeOffset SavedAt, PackageState State);
    private readonly object _gate = new();
    private readonly HashSet<string> _installing = [];
    private IReadOnlyList<Package>? _cache;
    public string Root { get; }
    public event Action? Changed;

    public DownloadedPackagesService() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "BetterLuaTools", "Downloads")) { }
    internal DownloadedPackagesService(string directory) => Root = Path.GetFullPath(directory);

    public void EnsureDirectory()
    {
        Directory.CreateDirectory(Root);
        if (File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Redirected package directory");
    }

    private string DirectoryFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid package identity");
        string directory = Path.Combine(Root, id);
        if ((Directory.Exists(Root) && File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint))
            || (Directory.Exists(directory) && File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("Redirected package path");
        return directory;
    }

    public string PayloadPath(Package package)
    {
        if (package.AppId is <= 0 or >= 2_000_000_000 || package.Extension is not (".zip" or ".lua"))
            throw new InvalidDataException("Invalid game package");
        string path = Path.Combine(DirectoryFor(package.Id), package.AppId + package.Extension);
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Redirected package file");
        return path;
    }

    public IReadOnlyList<Package> Read(bool rescan = false)
    {
        lock (_gate)
        {
            if (_cache is not null && !rescan) return _cache;
            if (!Directory.Exists(Root)) return [];
            if (File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)) return [];
            var packages = new List<Package>();
            foreach (string directory in Directory.EnumerateDirectories(Root))
            {
                try
                {
                    string id = Path.GetFileName(directory);
                    string metadata = Path.Combine(DirectoryFor(id), "package.json");
                    if (!File.Exists(metadata) || new FileInfo(metadata).Length > 8192
                        || File.GetAttributes(metadata).HasFlag(FileAttributes.ReparsePoint)) continue;
                    var package = JsonSerializer.Deserialize<Package>(File.ReadAllText(metadata));
                    if (package is null || package.Id != id || package.Length < 0 || package.Length > 512L * 1024 * 1024
                        || package.Sha256 is null || package.Sha256.Length != 64 || !package.Sha256.All(Uri.IsHexDigit)
                        || !Enum.IsDefined(package.State)) continue;
                    _ = PayloadPath(package);
                    // A previous process may have ended during an install. The saved file stays retryable.
                    if (package.State == PackageState.Installing && !_installing.Contains(package.Id)) package = package with { State = PackageState.Ready };
                    packages.Add(package);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) { }
            }
            return _cache = packages.OrderByDescending(p => p.SavedAt).ToArray();
        }
    }

    public bool FileAvailable(Package package)
    {
        try { string path = PayloadPath(package); return File.Exists(path) && new FileInfo(path).Length == package.Length; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private void Write(Package package)
    {
        _ = Read();
        lock (_gate)
        {
            string directory = DirectoryFor(package.Id);
            string metadata = Path.Combine(directory, "package.json");
            string temporary = metadata + ".tmp";
            foreach (string path in new[] { metadata, temporary })
                if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Redirected package metadata");
            File.WriteAllText(temporary, JsonSerializer.Serialize(package));
            File.Move(temporary, metadata, overwrite: true);
            _cache = (_cache ?? []).Where(p => p.Id != package.Id).Append(package).OrderByDescending(p => p.SavedAt).ToArray();
        }
        Changed?.Invoke();
    }

    public void Mark(Package package, PackageState state)
    {
        lock (_gate)
        {
            if (state == PackageState.Installing) _installing.Add(package.Id); else _installing.Remove(package.Id);
        }
        Write(package with { State = state });
    }

    public async Task<int> RecoverTemporaryAsync(CancellationToken ct)
    {
        string temporary = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "downloads");
        if (!Directory.Exists(temporary) || File.GetAttributes(temporary).HasFlag(FileAttributes.ReparsePoint)) return 0;
        int count = 0;
        // Only the app's own staging folder. Never scan the user's general Downloads directory.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (string file in Directory.EnumerateFiles(temporary, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            string extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension is not (".zip" or ".lua")) continue;
            try
            {
                long? appId = extension == ".zip" ? LuaInstaller.AppIdForZip(file) : LuaInstaller.AppIdFromFileName(file);
                if (appId is null or <= 0 or >= 2_000_000_000 || new FileInfo(file).Length > 512L * 1024 * 1024) continue;
                await DownloadedImportService.InstallDownloadedPackageAsync(file, appId.Value,
                    (_, _) => Task.FromResult(false), ct, this);
                count++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { /* incomplete or unrelated files stay untouched */ }
        }
        return count;
    }

    internal async Task<Package> SaveValidatedAsync(string source, long appId, string provider, CancellationToken ct)
    {
        if (new FileInfo(source).Length > 512L * 1024 * 1024) throw new InvalidDataException("Oversized package");
        string digest;
        await using (var input = File.OpenRead(source)) digest = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
        var existing = Read().FirstOrDefault(p => p.AppId == appId && p.Sha256 == digest && FileAvailable(p));
        if (existing is not null) return existing;
        EnsureDirectory();
        var package = new Package(Guid.NewGuid().ToString("N"), appId, provider is "Walftech" or "OpenLua" or "Remlua" or "Local" or "OpenLuaPack" ? provider : "FastLua",
            Path.GetExtension(source).ToLowerInvariant(), digest, new FileInfo(source).Length, DateTimeOffset.UtcNow, PackageState.Ready);
        string directory = DirectoryFor(package.Id);
        Directory.CreateDirectory(directory);
        string destination = PayloadPath(package);
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await input.CopyToAsync(output, ct);
            await using (var verify = File.OpenRead(destination))
                if (Convert.ToHexString(await SHA256.HashDataAsync(verify, ct)) != digest) throw new InvalidDataException("Package changed during copy");
            Write(package);
            return package;
        }
        catch
        {
            try { File.Delete(destination); } catch (IOException) { }
            throw;
        }
    }

    public async Task<bool> InstallAsync(string id, Func<string, CancellationToken, Task<bool>> install, CancellationToken ct)
    {
        var package = Read().SingleOrDefault(p => p.Id == id) ?? throw new FileNotFoundException("Saved package missing");
        string path = PayloadPath(package);
        if (!FileAvailable(package)) throw new FileNotFoundException("Saved payload missing");
        await using (var input = File.OpenRead(path))
            if (Convert.ToHexString(await SHA256.HashDataAsync(input, ct)) != package.Sha256)
            { Mark(package, PackageState.Invalid); throw new InvalidDataException("Saved payload changed"); }
        Mark(package, PackageState.Installing);
        try
        {
            bool installed = await DownloadedImportService.InstallDownloadedPackageAsync(path, package.AppId, install, ct, keepFile: true);
            Mark(package, installed ? PackageState.Installed : PackageState.Ready);
            return installed;
        }
        catch { Mark(package, PackageState.Ready); throw; }
    }
}
