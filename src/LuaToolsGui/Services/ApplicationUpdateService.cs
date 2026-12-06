using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Strings = LuaToolsGui.Resources.Strings;

namespace LuaToolsGui.Services;

/// <summary>BetterLuaTools' own GitHub channel. Never uses the upstream LuaTools update feed or mirrors.</summary>
public sealed class ApplicationUpdateService : IDisposable
{
    public sealed record Release(string Version, string Url, string Sha256, long Size);
    public sealed record Snapshot(bool Busy, Release? Available, string Message);
    public sealed record Prepared(string Path, string Sha256, string Version);
    public static string CurrentVersion => typeof(ApplicationUpdateService).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly string _version;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private Snapshot _state = new(false, null, Strings.Update_Initial);
    public Snapshot State => Volatile.Read(ref _state);
    public event Action? Changed;
    public event Action<Release>? UpdateAvailable;
    private const long MaximumSize = 1024L * 1024 * 1024;

    public ApplicationUpdateService() : this(AppHttp.Create(TimeSpan.FromMinutes(10)),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterLuaTools", "updates"), CurrentVersion) { }

    internal ApplicationUpdateService(HttpClient http, string directory, string version)
    {
        _http = http;
        _directory = directory;
        _version = version;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BetterLuaTools/" + version);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    private void Set(bool busy, Release? release, string message)
    {
        Volatile.Write(ref _state, new Snapshot(busy, release, message));
        Changed?.Invoke();
    }

    internal static bool IsNewer(string candidate, string current)
    {
        if (!Regex.IsMatch(candidate, @"^v?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")) return false;
        if (!Version.TryParse(candidate.TrimStart('v'), out var next)) return false;
        string local = current.Split('+')[0];
        if (!Version.TryParse(local.Split('-')[0], out var installed)) return false;
        return next > installed || (next == installed && local.Contains('-'));
    }

    internal static Release? ParseRelease(string json, string current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!IsNewer(tag, current)) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AppConfig.UpdateAssetName) continue;
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            string digest = asset.GetProperty("digest").GetString() ?? "";
            long size = asset.GetProperty("size").GetInt64();
            string expectedPath = "/" + AppConfig.UpdateRepository + "/releases/download/" + tag + "/" + AppConfig.UpdateAssetName;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || uri.Host != "github.com" || uri.Port != 443 || uri.UserInfo.Length != 0
                || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != expectedPath
                || !Regex.IsMatch(digest, @"^sha256:[0-9a-fA-F]{64}$") || size is <= 0 or > MaximumSize)
                throw new InvalidDataException("Invalid BetterLuaTools release asset");
            return new(tag.TrimStart('v'), url, digest[7..].ToUpperInvariant(), size);
        }
        throw new InvalidDataException("Release has no verified x64 installer");
    }

    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (!await _operation.WaitAsync(0, ct)) return;
        var previous = State.Available;
        try
        {
            if (Program.OfflineMode) { Set(false, previous, Strings.Connection_Offline); return; }
            Set(true, previous, Strings.Update_Checking);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            using var response = await _http.GetAsync(AppConfig.UpdateApiUrl, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) { Set(false, null, Strings.Update_NoRelease); return; }
            response.EnsureSuccessStatusCode();
            var release = ParseRelease(await response.Content.ReadAsStringAsync(timeout.Token), _version);
            Set(false, release, release is null ? Strings.Update_Current : string.Format(Strings.Update_Available, release.Version));
            if (release is not null && previous?.Version != release.Version) UpdateAvailable?.Invoke(release);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Set(false, previous, Strings.Add_Status_Cancelled); }
        catch (Exception ex)
        {
            PluginLog.Log("BetterLuaTools update check: " + ex.GetType().Name);
            Set(false, previous, Strings.Update_Failed);
        }
        finally { _operation.Release(); }
    }

    public async Task<Prepared?> PrepareAsync(CancellationToken ct = default)
    {
        if (!await _operation.WaitAsync(0, ct)) return null;
        string? partial = null;
        var release = State.Available;
        try
        {
            if (release is null || Program.OfflineMode) return null;
            Set(true, release, Strings.Update_Downloading);
            string folder = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            partial = Path.Combine(folder, AppConfig.UpdateAssetName + ".part");
            using var response = await _http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, ct)) != 0)
                {
                    total += count;
                    if (total > release.Size) throw new InvalidDataException("Oversized update");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                if (total != release.Size) throw new InvalidDataException("Incomplete update");
            }
            await using (var stream = File.OpenRead(partial))
                if (Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != release.Sha256)
                    throw new InvalidDataException("Update hash mismatch");
            string ready = Path.Combine(folder, AppConfig.UpdateAssetName);
            File.Move(partial, ready);
            partial = null;
            Set(false, release, Strings.Update_Ready);
            return new(ready, release.Sha256, release.Version);
        }
        catch (OperationCanceledException) { Set(false, release, Strings.Add_Status_Cancelled); return null; }
        catch (Exception ex)
        {
            PluginLog.Log("BetterLuaTools update download: " + ex.GetType().Name);
            Set(false, release, Strings.Update_Failed);
            return null;
        }
        finally
        {
            if (partial is not null) try { File.Delete(partial); } catch (IOException) { }
            _operation.Release();
        }
    }

    public void Dispose() => _http.Dispose();
}
