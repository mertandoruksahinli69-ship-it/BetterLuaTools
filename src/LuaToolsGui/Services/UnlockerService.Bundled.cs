using System.IO;
using System.IO.Compression;

namespace LuaToolsGui.Services;

public partial class UnlockerService
{
    public const string BundledVersion = "v1.0.4";
    private const string BundledResource = "LuaToolsGui.Resources.BetterSteamTools-v1.0.4.zip";
    public const string OpenSteamToolBundledVersion = "1.4.8";
    private const string OpenSteamToolResource = "LuaToolsGui.Resources.OpenSteamTool-1.4.8.zip";
    // Live crash dump: upstream 1.4.8 faults in OpenSteamTool.dll on this exact Steam client build.
    internal static bool IsUpstreamBundleIncompatible(string steamClientHash) => steamClientHash.Equals(
        "253e0a11a4415b38c78a42f7bdd6ecc426455f06c1ba6453a48090df3142dbbc", StringComparison.OrdinalIgnoreCase);

    public bool RequiresCompatibilityBackend
    {
        get
        {
            try
            {
                string? path = steam.EffectivePath is { } root ? Path.Combine(root, "steamclient64.dll") : null;
                return path is not null && File.Exists(path) && IsUpstreamBundleIncompatible(AssetHash.OfFile(path));
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
    internal static readonly IReadOnlyDictionary<string, string> OpenSteamToolHashes = new Dictionary<string, string>
    {
        ["dwmapi.dll"] = "cc086189e9ae5f6fec1b9839110fd5ec5836e86989cb5f15cab80bb813df44f8",
        ["xinput1_4.dll"] = "730d6e3c1216228392cf336127ad663564cafdb560faf3ae8bdfcc8ca6f38a27",
        ["OpenSteamTool.dll"] = "b2ed24e0b4e2d0dae4caa8817ed4c0c34af8fdf056f356fd697ae1356ea22581"
    };
    internal static readonly IReadOnlyDictionary<string, string> BundledHashes = new Dictionary<string, string>
    {
        ["dwmapi.dll"] = "e1d026e903f38fed22c82be137a92cf30b1848621f6f7977c1a3e4d389687aab",
        ["xinput1_4.dll"] = "4e635c3e02d0687898342299fcb9ed698bfd2ae8ae64b3dada47ebc5dce359f7",
        ["OpenSteamTool.dll"] = "fe849c7e2b532e4e54f2d0bdce94e03f0aeffe69a64e9601a775f16fab6cdef7"
    };

    private static bool MatchesBundled(string root) => MatchesPackage(root, BundledHashes);

    private static bool MatchesPackage(string root, IReadOnlyDictionary<string, string> hashes)
    {
        try
        {
            return hashes.All(pair => File.Exists(Path.Combine(root, pair.Key)) &&
                AssetHash.OfFile(Path.Combine(root, pair.Key)).Equals(pair.Value, StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public bool HasBetterSteamTools =>
        SelectedMode == Models.UnlockerMode.Bst && steam.EffectivePath is { } root &&
        BundledHashes.Keys.All(name => File.Exists(Path.Combine(root, name)) &&
            new FileInfo(Path.Combine(root, name)).Length > 0);

    public bool HasCompatibleLuaBackend => SelectedMode == Models.UnlockerMode.Custom ||
        (SelectedMode is Models.UnlockerMode.Bst or Models.UnlockerMode.Ost &&
            steam.EffectivePath is { } root && BundledHashes.Keys.All(name =>
                File.Exists(Path.Combine(root, name)) && new FileInfo(Path.Combine(root, name)).Length > 0));

    /// <summary>Uses the exact locally supplied Release, without contacting GitHub or loading its DLLs.</summary>
    public Task<Models.ModeInstallResult> InstallBundledAsync(CancellationToken ct = default) =>
        InstallBundledPackageAsync(BundledResource, BundledHashes, BundledVersion, Models.UnlockerMode.Bst, ct);

    public Task<Models.ModeInstallResult> InstallBundledOpenSteamToolAsync(CancellationToken ct = default) =>
        RequiresCompatibilityBackend ? Task.FromResult(Models.ModeInstallResult.Fail(Resources.Strings.Mode_Err_UpstreamIncompatible))
        : InstallBundledPackageAsync(OpenSteamToolResource, OpenSteamToolHashes, OpenSteamToolBundledVersion, Models.UnlockerMode.Ost, ct);

    private Task<Models.ModeInstallResult> InstallBundledPackageAsync(string resource,
        IReadOnlyDictionary<string, string> hashes, string version, Models.UnlockerMode mode, CancellationToken ct) => Task.Run(() =>
    {
        string? root = steam.EffectivePath;
        if (root is null || !steam.IsValid)
            return Models.ModeInstallResult.Fail(Resources.Strings.Err_SteamNotFound);
        string staging = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "mode", Guid.NewGuid().ToString("N"));
        var previous = new Dictionary<string, byte[]?>();
        var changed = new List<string>();
        try
        {
            Directory.CreateDirectory(staging);
            using (var stream = typeof(UnlockerService).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidDataException("Missing bundled BetterSteamTools package"))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                foreach (var (name, hash) in hashes)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = zip.GetEntry(name) ?? throw new InvalidDataException("Incomplete bundled package");
                    string staged = Path.Combine(staging, name);
                    entry.ExtractToFile(staged);
                    if (!AssetHash.OfFile(staged).Equals(hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Bundled file verification failed");
                }
            }

            // Check every destination before writing; never follow a redirected payload path.
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Redirected Steam directory");
            foreach (string name in hashes.Keys.Append("opensteamtool.toml"))
            {
                string target = Path.Combine(root, name);
                if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Redirected payload file");
                previous[target] = File.Exists(target) ? File.ReadAllBytes(target) : null;
            }
            foreach (string name in hashes.Keys)
            {
                ct.ThrowIfCancellationRequested();
                string target = Path.Combine(root, name);
                changed.Add(target);
                File.Copy(Path.Combine(staging, name), target, overwrite: true);
            }
            changed.Add(Path.Combine(root, "opensteamtool.toml"));
            EnsureOpenSteamToolLuaPath(root);
            settings.SelectedMode = mode.ToString();
            cache.OpenSteamToolsInstalledVersion = version;
            cache.OpenSteamToolsInstalledZipDigest = null;
            return Models.ModeInstallResult.Ok();
        }
        catch (Exception ex)
        {
            foreach (string target in changed.AsEnumerable().Reverse())
            {
                try
                {
                    if (previous[target] is { } bytes) File.WriteAllBytes(target, bytes);
                    else File.Delete(target);
                }
                catch (Exception rollback) { PluginLog.Log($"Bundled mode rollback: {rollback.GetType().Name}"); }
            }
            PluginLog.Log($"Bundled mode installation: {ex.GetType().Name}");
            return Models.ModeInstallResult.Fail(ex is OperationCanceledException
                ? Resources.Strings.Err_Cancelled : Resources.Strings.LocalMode_InstallFailed);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch { /* best effort */ }
        }
    }, ct);
}
