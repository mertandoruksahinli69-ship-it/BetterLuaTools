using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Reflection.PortableExecutable;
using LuaToolsGui.Models;

namespace LuaToolsGui.Services;

/// <summary>Installed plugin state compared with this build's verified embedded package.</summary>
public sealed record PluginStatus(
    bool FrontendInstalled,
    bool DllInstalled,
    bool DllMatches,       // every loader slot and companion match the embedded package/system DLL
    string? InstalledTag,  // from the on-disk manifest (null if never installed / no manifest)
    string? LatestTag,
    bool UpdateAvailable,
    bool MillenniumPresent,
    bool Offline);         // retained for existing UI consumers; local checks do not need internet

/// <summary>
/// Installs, repairs and removes the plugin using only the embedded LTSP v2.2 package.
/// The frontend is extracted to %AppData%\LuaToolsGui\plugin; its loader goes into the Steam root.
/// Pinned hashes and executable architecture are verified before replacing files. No release feed,
/// remote asset URL or upstream updater is used. The DLL
/// is locked while Steam runs, so DLL install/uninstall stops Steam first (via <see cref="SteamService"/>)
/// and relaunches it if it was up.
///
/// Steam is launched with a dynamically selected free CDP port. The injector discovers the actual
/// browser endpoint and migrates external/legacy launches automatically when no game is running.
/// </summary>
public class PluginInstallerService(SteamService steam, CefInjectorService injector,
    SteamStartupService? startup = null, string? frontendDirectory = null)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private const string PluginZipAsset = "plugin.zip";

    /// <summary>The one DLL-proxy slot the loader ships as. <c>winmm.dll</c> is loaded dynamically (audio)
    /// by steam.exe, is never a KnownDLL on Win10 or Win11, and isn't claimed by Millennium (wsock32/
    /// version), or OpenSteamTool (dwmapi/xinput). Its old weakness (load timing isn't guaranteed relative
    /// to steamwebhelper's launch) no longer matters now that CDP is opened by launch switches instead of a
    /// hook this DLL installs: there's no launch to catch a deadline for anymore, just "eventually load
    /// while Steam is running." Other slots were each dead ends: bcrypt is KnownDLLs-forced on Win10,
    /// and psapi and dbghelp don't load reliably enough.</summary>
    private sealed record LoaderSlot(string DllAsset, string RealName, string SystemSourceName);

    internal static Machine ReadMachine(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        return pe.PEHeaders.CoffHeader.Machine;
    }

    internal static string SystemLibraryFor(string executable, string name) =>
        Path.Combine(Environment.GetFolderPath(ReadMachine(executable) switch
        {
            Machine.I386 => Environment.SpecialFolder.SystemX86,
            Machine.Amd64 => Environment.SpecialFolder.System,
            _ => throw new InvalidDataException("Unsupported Steam architecture")
        }), name);

    private string SystemSourcePath(LoaderSlot slot) => SystemLibraryFor(
        SteamService.SteamExePathFor(SteamDir!), slot.SystemSourceName);

    private bool CompanionMatches(LoaderSlot slot)
    {
        try
        {
            return SlotRealPath(slot) is { } path && File.Exists(path)
                && AssetHash.OfFile(path) == AssetHash.OfFile(SystemSourcePath(slot));
        }
        catch { return false; }
    }

    // Keep the forwarding companion and proxy together. A missing, stale or wrong-bitness
    // companion can stop Steam before it creates a window even when the proxy hash is current.
    internal static Action ReplaceLoaderPair(string executable, string proxy, string systemLibrary,
        string proxyTarget, string realTarget)
    {
        var machine = ReadMachine(executable);
        if (ReadMachine(proxy) != machine || ReadMachine(systemLibrary) != machine)
            throw new InvalidDataException("Steam and plugin DLL architectures do not match");
        string[] targets = [realTarget, proxyTarget];
        var previous = targets.ToDictionary(p => p, p => File.Exists(p) ? File.ReadAllBytes(p) : null);
        var changed = new List<string>();
        void Restore()
        {
            foreach (string path in changed.AsEnumerable().Reverse())
                if (previous[path] is { } bytes) File.WriteAllBytes(path, bytes);
                else File.Delete(path);
        }
        void Replace(string source, string target)
        {
            string staged = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, staged);
                File.Move(staged, target, overwrite: true);
                changed.Add(target);
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }
        try
        {
            Replace(systemLibrary, realTarget);
            Replace(proxy, proxyTarget);
            return Restore;
        }
        catch { Restore(); throw; }
    }

    private static readonly LoaderSlot[] Slots =
    {
        new("winmm.dll", "winmm_real.dll", "winmm.dll"),
    };

    // Old slots to clean up on install/update: if left in the Steam root they'd load and run the loader
    // payload an extra time (double LuaTools launch), and bcrypt/dbghelp specifically would still install
    // their own now-obsolete CreateProcessInternalW hook from the old shipped binary. Covers the shipped
    // bcrypt dual-slot build and the psapi/dbghelp test builds some users received during this
    // investigation. *_real are their forwarding companions.
    private static readonly string[] LegacyDllNames =
        { "bcrypt.dll", "bcrypt_real.dll", "psapi.dll", "dbghelp.dll", "dbghelp_real.dll" };

    // Remove the legacy marker: it enables Steam's default 8080 endpoint. Launch switches now
    // enable debugging on an available port. Directory.Delete(false) removes a junction itself only.
    private string? CdpMarkerPath => SteamDir is { } s ? Path.Combine(s, ".cef-enable-remote-debugging") : null;

    internal static void RemoveCdpMarkerJunction(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(path, recursive: false);
            else File.Delete(path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (UnauthorizedAccessException) { PluginLog.Log("Could not remove the legacy CDP marker: access denied."); }
        catch (IOException) { PluginLog.Log("Could not remove the legacy CDP marker: file busy."); }
    }

    private string FrontendDir => frontendDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LuaToolsGui", "plugin");
    private string LuatoolsJsPath => Path.Combine(FrontendDir, "public", "luatools.js");
    private string ManifestPath => Path.Combine(FrontendDir, "installed.json");

    private string? SteamDir => steam.EffectivePath;
    private string? SlotPath(LoaderSlot slot) => SteamDir is { } s ? Path.Combine(s, slot.DllAsset) : null;
    private string? SlotRealPath(LoaderSlot slot) => SteamDir is { } s ? Path.Combine(s, slot.RealName) : null;
    private IEnumerable<string> LegacyDllPaths =>
        SteamDir is { } s ? LegacyDllNames.Select(n => Path.Combine(s, n)) : Enumerable.Empty<string>();

    // ── DLL-update testing switch ──
    // Drop `.luatools-dll-update-disabled` in the Steam root to stop the app from replacing any installed
    // loader slot (auto OR manual), so hand-placed test builds survive updates. Delete the file to resume
    // normal DLL updates. Frontend updates are unaffected. Re-read on every update, so toggling needs no
    // restart. Mirrors the DLL's own `.luatools-cdp-hook-disabled` marker idiom.
    private const string DllUpdateDisabledMarker = ".luatools-dll-update-disabled";
    private bool DllUpdateDisabled =>
        SteamDir is { } s && File.Exists(Path.Combine(s, DllUpdateDisabledMarker));

    public bool MillenniumPresent =>
        SteamDir is { } s && File.Exists(Path.Combine(s, "millennium", "lib", "millennium.dll"));

    // ── manifest (records the installed tag + asset hashes, for status/update detection) ──
    private sealed class Manifest
    {
        public string? Tag { get; set; }
        public Dictionary<string, string>? DllShas { get; set; } // DllAsset name -> sha256, one per slot
        public string? ZipSha { get; set; }
        /// <summary>Millennium config path → the exact enabledPlugins entries we removed there on install,
        /// so uninstall can restore Millennium's luatools plugin verbatim.</summary>
        public Dictionary<string, List<string>>? DisabledMillenniumEntries { get; set; }
    }

    private Manifest? ReadManifest()
    {
        try
        {
            return File.Exists(ManifestPath)
                ? JsonSerializer.Deserialize<Manifest>(File.ReadAllText(ManifestPath), JsonOpts)
                : null;
        }
        catch { return null; }
    }

    private void WriteManifest(Manifest m)
    {
        Directory.CreateDirectory(FrontendDir);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(m));
    }

    /// <summary>Fast, network-free check: the plugin frontend + a loader slot are both present. Used by the
    /// first-run onboarding gate. Both this and <see cref="GetStatusAsync"/> use local package data.</summary>
    public bool IsInstalledLocally() =>
        File.Exists(LuatoolsJsPath)
        && (Slots.Any(s => SlotPath(s) is { } p && File.Exists(p)) || LegacyDllPaths.Any(File.Exists));

    public Task<PluginStatus> GetStatusAsync(bool force = false, CancellationToken ct = default)
    {
        bool frontend = File.Exists(LuatoolsJsPath);
        // "installed" if AT LEAST ONE slot's proxy is present. A partial/mid-migration state still counts
        // as installed and eligible for auto-update, rather than showing "not installed". An OLD loader
        // (psapi/dbghelp) also still counts. Otherwise a user who hasn't migrated shows "not installed"
        // and the auto-update gate (UpdateAvailable) never fires, stranding them on the dead loader.
        bool anySlotPresent = Slots.Any(slot => SlotPath(slot) is { } p && File.Exists(p));
        bool legacy = LegacyDllPaths.Any(File.Exists);
        bool loader = anySlotPresent || legacy;

        if (loader && CdpMarkerPath is { } liveMarkerPath)
            RemoveCdpMarkerJunction(liveMarkerPath);

        var manifest = ReadManifest();
        var latest = BundledRelease();

        // dllMatches = true only when EVERY slot's proxy is present and matches its release asset digest.
        bool dllMatches = Slots.All(slot =>
            SlotPath(slot) is { } p && File.Exists(p) &&
            AssetDigest(latest, slot.DllAsset) is { } digest &&
            AssetHash.OfFile(p) == digest && CompanionMatches(slot));
        bool installed = frontend && loader;
        // `|| legacy` keeps a leftover/locked legacy dll getting swept on subsequent auto-updates until gone.
        bool updateAvailable = installed && (manifest?.Tag != latest.TagName || !dllMatches || legacy);

        return Task.FromResult(new PluginStatus(frontend, loader, dllMatches, manifest?.Tag, latest.TagName, updateAvailable,
            MillenniumPresent, Offline: false));
    }

    // ── Install / update ──
    public Task<(bool ok, string? error)> InstallAsync(IProgress<double?>? progress, CancellationToken ct = default)
    {
        progress?.Report(null);
        return InstallBundledAsync(ct);
    }

    public Task<(bool ok, string? error)> InstallBundledAsync(CancellationToken ct = default) =>
        InstallReleaseAsync(BundledRelease(), ct);

    private static GithubRelease BundledRelease() => new()
        {
            TagName = "v2.2",
            Assets =
            [
                new() { Name = "plugin.zip", DownloadUrl = "plugin.zip", Digest = "sha256:b872baa364562cc57421819f46eaede64c18131cdb0acccee42b460dcba367bb" },
                new() { Name = "winmm.dll", DownloadUrl = "winmm.dll", Digest = "sha256:dc1594774d3003f7c82fbcdaac4cc9bbc81d7ee2ab82dd5f47c4f04cc3bd8236" }
            ]
        };

    private async Task<(bool ok, string? error)> InstallReleaseAsync(GithubRelease latest,
        CancellationToken ct)
    {
        if (SteamDir is not { } steamDir) return (false, Resources.Strings.Plugin_Err_SteamNotFound);
        void Acquire(string url, string destination)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = typeof(PluginInstallerService).Assembly.GetManifestResourceStream("LuaToolsGui.Resources.SteamPlugin-v2.2.zip")
                ?? throw new InvalidDataException("Missing bundled Steam plugin");
            using var archive = new ZipArchive(stream);
            (archive.GetEntry(url) ?? throw new InvalidDataException("Incomplete bundled Steam plugin")).ExtractToFile(destination);
        }

        var zipAsset = FindAsset(latest, PluginZipAsset);
        if (zipAsset is null)
            return (false, string.Format(Resources.Strings.Plugin_Err_MissingAssets, latest.TagName, PluginZipAsset, Slots[0].DllAsset));
        var slotAssets = new Dictionary<LoaderSlot, GithubAsset>();
        foreach (var slot in Slots)
        {
            if (FindAsset(latest, slot.DllAsset) is not { } asset)
                return (false, string.Format(Resources.Strings.Plugin_Err_MissingAssets, latest.TagName, PluginZipAsset, slot.DllAsset));
            slotAssets[slot] = asset;
        }

        string tmp = Path.Combine(Path.GetTempPath(), "luatools-plugin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        Dictionary<string, List<string>>? disabledMillenniumEntries = null;
        var previousManifest = ReadManifest();
        string frontendBackup = FrontendDir + ".backup-" + Guid.NewGuid().ToString("N");
        bool frontendChanged = false;
        bool completed = false;
        try
        {
            string zipPath = Path.Combine(tmp, PluginZipAsset);
            Acquire(zipAsset.DownloadUrl, zipPath);
            var slotDlPaths = new Dictionary<LoaderSlot, string>();
            foreach (var (slot, asset) in slotAssets)
            {
                string p = Path.Combine(tmp, slot.DllAsset);
                Acquire(asset.DownloadUrl, p);
                slotDlPaths[slot] = p;
            }

            // Verify each against its release asset digest before touching anything on disk.
            string zipSha = AssetHash.OfFile(zipPath);
            if (AssetDigest(latest, PluginZipAsset) is { } zd && zipSha != zd)
                return (false, string.Format(Resources.Strings.Plugin_Err_VerifyFailed, PluginZipAsset));
            var slotShas = new Dictionary<LoaderSlot, string>();
            foreach (var (slot, p) in slotDlPaths)
            {
                string sha = AssetHash.OfFile(p);
                slotShas[slot] = sha;
                if (AssetDigest(latest, slot.DllAsset) is { } dd && sha != dd)
                    return (false, string.Format(Resources.Strings.Plugin_Err_VerifyFailed, slot.DllAsset));
                if (ReadMachine(p) != ReadMachine(SteamService.SteamExePathFor(steamDir)))
                    return (false, string.Format(Resources.Strings.Plugin_Err_VerifyFailed, slot.DllAsset));
            }

            // Validate staging before replacing an installed frontend; preserve it for rollback.
            string stagedFrontend = Path.Combine(tmp, "frontend");
            ZipFile.ExtractToDirectory(zipPath, stagedFrontend);
            NormalizeFrontendLayout(stagedFrontend);
            if (!File.Exists(Path.Combine(stagedFrontend, "public", "luatools.js")))
                return (false, Resources.Strings.Plugin_Err_NoLuatoolsJs);
            Directory.CreateDirectory(Path.GetDirectoryName(FrontendDir)!);
            if (Directory.Exists(FrontendDir)) Directory.Move(FrontendDir, frontendBackup);
            frontendChanged = true;
            Directory.Move(stagedFrontend, FrontendDir);
            // Preserve the original Add via LuaTools frontend. CefInjectorService appends
            // the bundled Walftech action without replacing the original source/FastFetch flow.

            // Get the frontend live in THIS running process immediately. Don't wait on the Steam restart
            // below. A relaunched LuaTools.exe would hit the single-instance mutex against this very
            // process (the one the user is using right now to click Install) and exit quietly without ever
            // taking over, so nothing would otherwise pick up the new file until a manual app restart.
            await injector.ReloadPluginFilesAsync();

            // 2) Loader DLLs → Steam root, but ONLY when at least one slot actually changed, OR a legacy
            //    slot is still present and must be removed. Both slots are always installed/updated
            //    together (never partially out of date relative to each other). The DLLs are locked while
            //    Steam runs, so either condition means stopping+restarting Steam; a frontend-only update
            //    (the common case) skips all of that and applies with zero Steam disruption.
            // Testing switch: when `.luatools-dll-update-disabled` is present, never touch any on-disk DLL
            // (so hand-placed test builds aren't clobbered), and thus never stop/restart Steam for it either.
            bool legacyPresent = LegacyDllPaths.Any(File.Exists);
            bool anySlotNeedsUpdate = Slots.Any(slot =>
                SlotPath(slot) is not { } cur || !File.Exists(cur) || AssetHash.OfFile(cur) != slotShas[slot]
                || !CompanionMatches(slot));
            bool dllNeedsUpdate = !DllUpdateDisabled && (anySlotNeedsUpdate || legacyPresent);
            if (dllNeedsUpdate)
            {
                bool wasRunning = steam.IsSelectedSteamRunning();
                steam.StopSteam();
                await Task.Delay(1200, ct); // let file handles on the loader DLLs release after the kill

                var rollbacks = new List<Action>();
                try
                {
                foreach (var slot in Slots)
                {
                    rollbacks.Add(ReplaceLoaderPair(SteamService.SteamExePathFor(steamDir),
                        slotDlPaths[slot], SystemSourcePath(slot), Path.Combine(steamDir, slot.DllAsset),
                        Path.Combine(steamDir, slot.RealName)));
                }
                // Remove any legacy slot (psapi/dbghelp + their _real). Leaving one would run the loader
                // payload an extra time (double LuaTools launch / CDP hook).
                foreach (var legacy in LegacyDllPaths)
                    if (File.Exists(legacy)) { try { File.Delete(legacy); } catch { /* locked/again next time */ } }

                // 3) A live Millennium luatools plugin would inject the frontend redundantly. Disable it in
                //    Millennium's config (reversibly) so LuaLoader is the sole injector (leaves the Millennium
                //    mod itself alone). Steam is stopped here, so the edit can't be clobbered and takes effect
                //    on the restart below. Also migrate away any leftover folder-rename from older builds.
                if (MillenniumPresent)
                {
                    RestoreMillenniumPluginFolder(steamDir);
                    disabledMillenniumEntries = SetMillenniumLuatoolsEnabled(enable: false);
                }

                // Clear the legacy fixed-port marker before launching with an automatic port.
                if (CdpMarkerPath is { } beforeLaunchMarker) RemoveCdpMarkerJunction(beforeLaunchMarker);
                if (wasRunning)
                {
                    var result = await (startup ?? new SteamStartupService(steam, new SettingsService())).StartAsync(ct: ct);
                    if (!result.Started) throw new IOException(result.Error);
                }
                }
                catch
                {
                    steam.StopSteam();
                    foreach (var rollback in rollbacks.AsEnumerable().Reverse()) rollback();
                    if (wasRunning) steam.StartSteam();
                    throw;
                }
            }

            if (CdpMarkerPath is { } markerPath)
                RemoveCdpMarkerJunction(markerPath);

            WriteManifest(new Manifest
            {
                Tag = latest.TagName,
                DllShas = slotShas.ToDictionary(kv => kv.Key.DllAsset, kv => kv.Value),
                ZipSha = zipSha,
                DisabledMillenniumEntries = disabledMillenniumEntries is { Count: > 0 }
                    ? disabledMillenniumEntries : previousManifest?.DisabledMillenniumEntries,
            });
            completed = true;
            return (true, null);
        }
        catch (Exception ex)
        {
            if (frontendChanged)
                try
                {
                    if (Directory.Exists(FrontendDir)) Directory.Delete(FrontendDir, recursive: true);
                    if (Directory.Exists(frontendBackup)) Directory.Move(frontendBackup, FrontendDir);
                    await injector.ReloadPluginFilesAsync();
                }
                catch (Exception rollback) { return (false, ex.Message + " / " + rollback.Message); }
            return (false, ex.Message);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { /* temp cleanup */ }
            if (completed)
                try { if (Directory.Exists(frontendBackup)) Directory.Delete(frontendBackup, recursive: true); } catch { }
        }
    }

    // ── Uninstall ──
    public Task<(bool ok, string? error)> UninstallAsync(CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            bool wasRunning = steam.IsSelectedSteamRunning();
            string? error = null;
            try
            {
                // Read the manifest BEFORE the FrontendDir delete below wipes it. It holds the exact
                // enabledPlugins entries we stripped from Millennium's config at install time.
                var manifest = ReadManifest();

                steam.StopSteam();
                await Task.Delay(1200, ct);

                foreach (var slot in Slots)
                {
                    if (SlotPath(slot) is { } bp && File.Exists(bp)) File.Delete(bp);
                    if (SlotRealPath(slot) is { } br && File.Exists(br)) File.Delete(br);
                }
                foreach (var legacy in LegacyDllPaths)
                    if (File.Exists(legacy)) File.Delete(legacy);
                if (CdpMarkerPath is { } markerPath) RemoveCdpMarkerJunction(markerPath);
                if (Directory.Exists(FrontendDir)) Directory.Delete(FrontendDir, recursive: true);

                // Give Millennium its luatools plugin back: we're the ones who disabled it. Steam is
                // stopped here, so the edit sticks and applies on the restart below.
                if (MillenniumPresent)
                    SetMillenniumLuatoolsEnabled(enable: true, restore: manifest?.DisabledMillenniumEntries);

                // Stop injecting the now-deleted content immediately, same reasoning as InstallAsync.
                await injector.ReloadPluginFilesAsync();

            }
            catch (Exception ex) { error = ex.Message; }

            // A failed file removal must not leave a previously running Steam closed.
            // Also surface a failed relaunch instead of reporting a successful uninstall.
            if (wasRunning)
            {
                try
                {
                    var result = await (startup ?? new SteamStartupService(steam, new SettingsService())).StartAsync();
                    if (!result.Started) error ??= result.Error ?? Resources.Strings.Steam_StartupFailed;
                }
                catch (Exception ex) { error ??= ex.Message; }
            }
            return (error is null, error);
        }, ct);
    }

    // ── Millennium coexistence: disable its luatools plugin via config (reversible), not folder-rename ──

    private const string MillenniumPluginName = "luatools";
    private const string MillenniumDisabledName = MillenniumPluginName + ".disabled-by-luatools";

    /// <summary>Options for rewriting Millennium's config. The <see cref="DefaultJsonTypeInfoResolver"/> is
    /// REQUIRED, not cosmetic: re-enabling adds CLR-backed <see cref="JsonValue"/> nodes (from plain strings),
    /// and serializing those through custom options without a resolver throws
    /// "JsonSerializerOptions instance must specify a TypeInfoResolver". Removal-only writes happen to work
    /// without it (all surviving nodes are JsonElement-backed from Parse), so the failure would only ever
    /// surface on uninstall. Silently, inside the best-effort catch.</summary>
    private static readonly JsonSerializerOptions ConfigWriteOpts = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary>Every place Millennium might keep its config.json, newest first. Legacy Millennium used
    /// <c>&lt;steam&gt;\ext\config.json</c>; current uses <c>&lt;steam&gt;\millennium\config\config.json</c>;
    /// an intermediate build used <c>&lt;steam&gt;\millennium\config.json</c>. A <c>MILLENNIUM__CONFIG_PATH</c>
    /// env var overrides the directory. Both real files can coexist, so callers edit *every* one present.</summary>
    private IEnumerable<string> MillenniumConfigPaths()
    {
        if (SteamDir is not { } s) yield break;
        yield return Path.Combine(s, "millennium", "config", "config.json");
        yield return Path.Combine(s, "millennium", "config.json");
        yield return Path.Combine(s, "ext", "config.json");
        var env = Environment.GetEnvironmentVariable("MILLENNIUM__CONFIG_PATH");
        if (!string.IsNullOrWhiteSpace(env))
            yield return Path.Combine(env, "config.json");
    }

    /// <summary>True if an enabledPlugins entry refers to our plugin. The entry's leading space-delimited
    /// token is the plugin id; Millennium versions store it as <c>luatools</c>, <c>luatools LUA</c>
    /// (name + backend), or (from the old rename) <c>luatools.disabled-by-luatools[ LUA]</c>.</summary>
    private static bool IsLuatoolsEntry(string entry)
    {
        string token = entry.Split(' ', 2)[0];
        return token.Equals(MillenniumPluginName, StringComparison.OrdinalIgnoreCase)
            || token.Equals(MillenniumDisabledName, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonArray? NestedEnabled(JsonObject root) =>
        root["plugins"] is JsonObject p ? p["enabledPlugins"] as JsonArray : null;
    private static JsonArray? FlatEnabled(JsonObject root) =>
        root["plugins.enabledPlugins"] as JsonArray; // stray dotted key some Millennium builds also write

    /// <summary>Remove (enable=false) or restore (enable=true) our plugin from <c>plugins.enabledPlugins</c>
    /// in every Millennium config that exists. On disable returns configPath → the exact entry strings
    /// removed, so uninstall can restore them verbatim (passed back in as <paramref name="restore"/>).
    /// Best-effort per file; edits a JSON DOM so all unrelated keys/plugins are preserved.</summary>
    private Dictionary<string, List<string>> SetMillenniumLuatoolsEnabled(
        bool enable, IReadOnlyDictionary<string, List<string>>? restore = null)
    {
        var removedMap = new Dictionary<string, List<string>>();
        foreach (string path in MillenniumConfigPaths())
        {
            try
            {
                if (!File.Exists(path)) continue;
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) continue;
                bool changed = false;

                if (!enable)
                {
                    // Record only the nested (real) array's removals for restore; the flat dotted key is a
                    // stray duplicate some builds write. Scrub it, but never restore into it.
                    var removed = new List<string>();
                    if (NestedEnabled(root) is { } nested)
                        for (int i = nested.Count - 1; i >= 0; i--)
                            if (nested[i]?.GetValue<string>() is { } v && IsLuatoolsEntry(v))
                            {
                                removed.Add(v);
                                nested.RemoveAt(i);
                                changed = true;
                            }
                    if (FlatEnabled(root) is { } flat)
                        for (int i = flat.Count - 1; i >= 0; i--)
                            if (flat[i]?.GetValue<string>() is { } v && IsLuatoolsEntry(v))
                            {
                                flat.RemoveAt(i);
                                changed = true;
                            }
                    if (removed.Count > 0)
                    {
                        removed.Reverse(); // preserve original order
                        removedMap[path] = removed;
                    }
                }
                else
                {
                    var arr = NestedEnabled(root); // restore only into the real nested array
                    if (arr is not null && !arr.Any(n => n?.GetValue<string>() is { } v && IsLuatoolsEntry(v)))
                    {
                        var toAdd = restore is not null && restore.TryGetValue(path, out var r) && r.Count > 0
                            ? r
                            : new List<string> { MillenniumPluginName };
                        foreach (string e in toAdd) arr.Add(e);
                        changed = true;
                    }
                }

                if (changed) File.WriteAllText(path, root.ToJsonString(ConfigWriteOpts));
            }
            catch { /* best effort per file. A locked/invalid config must not fail install/uninstall */ }
        }
        return removedMap;
    }

    /// <summary>Undo the previous folder-rename approach: bring <c>plugins\luatools</c> back to a normal
    /// state so only config governs enablement. If both the real and the renamed-aside folder exist
    /// (Millennium recreated it), drop the stale aside copy; otherwise rename the aside copy back.</summary>
    private static void RestoreMillenniumPluginFolder(string steamDir)
    {
        try
        {
            string dir = Path.Combine(steamDir, "millennium", "plugins");
            string real = Path.Combine(dir, MillenniumPluginName);
            string aside = Path.Combine(dir, MillenniumDisabledName);
            if (!Directory.Exists(aside)) return;
            if (Directory.Exists(real)) Directory.Delete(aside, recursive: true);
            else Directory.Move(aside, real);
        }
        catch { /* best effort */ }
    }

    /// <summary>If plugin.zip wrapped everything in a single top-level folder, hoist that folder's contents
    /// up so <c>public/luatools.js</c> sits directly under FrontendDir.</summary>
    private static void NormalizeFrontendLayout(string frontendDir)
    {
        if (Directory.Exists(Path.Combine(frontendDir, "public"))) return;
        foreach (var sub in Directory.GetDirectories(frontendDir))
        {
            if (!Directory.Exists(Path.Combine(sub, "public"))) continue;
            foreach (var entry in Directory.GetFileSystemEntries(sub))
            {
                string dest = Path.Combine(frontendDir, Path.GetFileName(entry));
                if (Directory.Exists(entry)) Directory.Move(entry, dest);
                else File.Move(entry, dest, overwrite: true);
            }
            try { Directory.Delete(sub, recursive: true); } catch { /* leftover wrapper */ }
            return;
        }
    }

    // ── Helpers (same shape as UnlockerService's) ──
    private static string? AssetDigest(GithubRelease r, string name) =>
        AssetHash.ParseDigest(r.Assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Digest);

    private static GithubAsset? FindAsset(GithubRelease r, string name) =>
        r.Assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

}
