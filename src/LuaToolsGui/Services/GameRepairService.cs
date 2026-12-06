using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;

namespace LuaToolsGui.Services;

/// <summary>Diagnoses fresh launch failures and requests Steam file validation.
/// Never creates licenses, modifies loaders or equates a URI request with successful repair.</summary>
public sealed partial class GameRepairService(SteamService steam, SteamLibraryService library,
    SettingsService settings, CacheService cache) : BackgroundService
{
    internal sealed record Failure(long AppId, int Code, DateTime At);
    internal sealed class LogCursor
    {
        internal long Position = -1;
        internal DateTime Created;
        internal string Partial = "";
    }
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LogCursor _gameLog = new(), _contentLog = new(), _consoleLog = new();
    private long? _pending;
    private bool _sawValidation;
    public string Status { get; private set; } = Resources.Strings.Repair_Idle;
    public event Action<string>? StatusChanged;
    internal Func<long, bool> RequestValidation { get; set; } = id =>
    {
        try
        {
            if (!steam.IsValid) return false;
            using var request = Process.Start(new ProcessStartInfo(SteamService.SteamExePathFor(steam.EffectivePath!),
                $"steam://validate/{id}") { UseShellExecute = true });
            return request is not null;
        }
        catch { return false; }
    };

    [GeneratedRegex(@"^\[(?<at>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\] AppID (?<id>\d+) no longer tracking PID \d+, exit code (?<code>-?\d+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FailureRegex();

    [GeneratedRegex(@"^\[(?<at>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\] GameAction \[AppID (?<id>\d+), ActionID \d+\] : LaunchApp failed with AppError_(?<code>28) with ", RegexOptions.CultureInvariant)]
    private static partial Regex MissingExecutableRegex();

    internal static Failure? ParseFailure(string line)
    {
        var m = FailureRegex().Match(line);
        bool missingExecutable = !m.Success;
        if (missingExecutable) m = MissingExecutableRegex().Match(line);
        if (!m.Success || !long.TryParse(m.Groups["id"].Value, out long id) || id is <= 0 or > int.MaxValue
            || !int.TryParse(m.Groups["code"].Value, out int code) || !(missingExecutable ? code == 28 : code is 51 or 80 or -1073741515 or -1073741819)
            || !DateTime.TryParseExact(m.Groups["at"].Value, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
        return new(id, code, at);
    }

    private string? LogPath(string file) => steam.EffectivePath is { } root ? Path.Combine(root, "logs", file) : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Baseline at EOF: never replay historical errors into downloads on app restart.
        try
        {
            try
            {
                ReadNewLines(LogPath("gameprocess_log.txt"), _gameLog);
                ReadNewLines(LogPath("console_log.txt"), _consoleLog);
                ReadNewLines(LogPath("content_log.txt"), _contentLog);
            }
            catch (Exception ex) { PluginLog.Log($"Game log baseline: {ex.GetType().Name}"); }
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ObserveContentAsync(ReadNewLines(LogPath("content_log.txt"), _contentLog), stoppingToken);
                    foreach (var line in ReadNewLines(LogPath("gameprocess_log.txt"), _gameLog)
                        .Concat(ReadNewLines(LogPath("console_log.txt"), _consoleLog)))
                        if (settings.AutoGameRepair && ParseFailure(line) is { } failure
                            && (DateTime.Now - failure.At).Duration() <= TimeSpan.FromMinutes(2))
                            await RepairAsync(failure, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { PluginLog.Log($"Game diagnosis: {ex.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task<string> RepairLastFailureAsync(CancellationToken ct = default)
    {
        try
        {
            var failure = await Task.Run(() => (Tail(LogPath("gameprocess_log.txt")) + "\n" + Tail(LogPath("console_log.txt")))
                .Split('\n').Select(line => ParseFailure(line.TrimEnd('\r'))).Where(f => f is not null).OrderBy(f => f!.At).LastOrDefault(), ct);
            if (failure is null) return Publish(Resources.Strings.Repair_NoError);
            return await RepairAsync(failure, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            PluginLog.Log($"Manual game diagnosis: {ex.GetType().Name}");
            return Publish(Resources.Strings.Repair_RequestFailed);
        }
    }

    internal async Task<string> RepairAsync(Failure failure, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            long id = failure.AppId;
            if (library.GetInstallDir(id) is null) return Publish(Resources.Strings.Repair_NotInstalled);
            if (failure.Code == 28) return Publish(string.Format(Resources.Strings.Repair_MissingExecutable, id));
            string content = Tail(LogPath("content_log.txt"));
            if (HasOwnershipDenial(content, failure))
                return Publish(string.Format(Resources.Strings.Repair_OwnershipDenied, id));
            if (Program.OfflineMode) return Publish(Resources.Strings.Connection_Offline);
            var state = content.Split('\n').LastOrDefault(l => l.Contains($"AppID {id} state changed : ", StringComparison.Ordinal));
            if (state?.Contains("App Running", StringComparison.Ordinal) == true)
                return Publish(Resources.Strings.Repair_GameRunning);
            if (_pending is not null) return Publish(Resources.Strings.Repair_AlreadyPending);
            if (cache.GameRepairAttemptAt(id) is { } attempted && DateTimeOffset.UtcNow - attempted < TimeSpan.FromHours(24))
                return Publish(string.Format(Resources.Strings.Repair_StillFailing, id));
            // A historical "Fully Installed" line is not evidence of this validation completing.
            ReadNewLines(LogPath("content_log.txt"), _contentLog);
            if (!RequestValidation(id)) return Publish(Resources.Strings.Repair_RequestFailed);
            cache.RecordGameRepairAttempt(id, DateTimeOffset.UtcNow);
            _pending = id;
            _sawValidation = false;
            return Publish(string.Format(Resources.Strings.Repair_Requested, id));
        }
        finally { _gate.Release(); }
    }

    internal static bool HasOwnershipDenial(string content, Failure failure) =>
        content.Split('\n').Any(line =>
            line.Contains($"AppID {failure.AppId} failed to update ownership ticket (Access Denied)", StringComparison.Ordinal)
            && line.Length > 21
            && DateTime.TryParseExact(line.Substring(1, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var at)
            && (at - failure.At).Duration() <= TimeSpan.FromMinutes(2));

    internal async Task ObserveContentAsync(IEnumerable<string> lines, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_pending is not { } id) return;
            foreach (string line in lines)
            {
                if (!line.Contains($"AppID {id} ", StringComparison.Ordinal)) continue;
                if (line.Contains("failed to update ownership ticket (Access Denied)", StringComparison.Ordinal))
                {
                    _pending = null;
                    Publish(string.Format(Resources.Strings.Repair_OwnershipDenied, id));
                    break;
                }
                if (line.Contains("App update changed :", StringComparison.Ordinal)
                    && line.Contains("Validating", StringComparison.Ordinal)) _sawValidation = true;
                if (line.Contains("update canceled", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("update stopped", StringComparison.OrdinalIgnoreCase))
                {
                    _pending = null;
                    Publish(Resources.Strings.Repair_ValidationStopped);
                    break;
                }
                if (_sawValidation && line.TrimEnd().EndsWith($"AppID {id} state changed : Fully Installed,", StringComparison.Ordinal))
                {
                    _pending = null;
                    Publish(string.Format(Resources.Strings.Repair_ValidationCompleted, id));
                    break;
                }
            }
        }
        finally { _gate.Release(); }
    }

    private string Publish(string message)
    {
        if (Status == message) return message;
        Status = message;
        if (StatusChanged is { } listeners)
            foreach (Action<string> listener in listeners.GetInvocationList())
                try { listener(message); } catch { /* UI lifetime must not stop diagnosis */ }
        return message;
    }

    internal static string[] ReadNewLines(string? path, LogCursor cursor)
    {
        lock (cursor) return ReadNewLinesLocked(path, cursor);
    }

    private static string[] ReadNewLinesLocked(string? path, LogCursor cursor)
    {
        if (path is null || !File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var created = File.GetCreationTimeUtc(path);
        if (cursor.Position < 0)
        {
            cursor.Position = stream.Length;
            cursor.Created = created;
            return [];
        }
        if (stream.Length < cursor.Position || created != cursor.Created)
        {
            cursor.Position = 0;
            cursor.Partial = "";
            cursor.Created = created;
        }
        stream.Position = cursor.Position;
        byte[] bytes = new byte[(int)Math.Min(stream.Length - stream.Position, 65536)];
        int count = stream.Read(bytes);
        cursor.Position += count;
        string text = cursor.Partial + Encoding.UTF8.GetString(bytes, 0, count);
        int end = text.LastIndexOf('\n');
        if (end < 0) { cursor.Partial = text.Length <= 4096 ? text : ""; return []; }
        cursor.Partial = text[(end + 1)..];
        if (cursor.Partial.Length > 4096) cursor.Partial = "";
        return text[..end].Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
    }

    private static string Tail(string? path)
    {
        if (path is null || !File.Exists(path)) return "";
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = Math.Max(0, file.Length - 262144);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
}
