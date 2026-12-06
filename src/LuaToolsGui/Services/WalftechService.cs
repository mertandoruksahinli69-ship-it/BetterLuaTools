using System.Windows;
using LuaToolsGui.Views;
using Strings = LuaToolsGui.Resources.Strings;

namespace LuaToolsGui.Services;

/// <summary>Independent background downloads with imports committed in request order.</summary>
public sealed class WalftechService : IDisposable
{
    private readonly DownloadedPackagesService? _savedPackages;
    private readonly Func<bool>? _useOpenLuaPack;
    public event Action? Changed;
    public WalftechService(LocalPackageService? local = null, DownloadedPackagesService? savedPackages = null)
    {
        _savedPackages = savedPackages;
        if (local is not null)
        {
            _useOpenLuaPack = () => local.UseOpenLuaPack;
            CreateLocalPackage = local.CreateAsync;
            CreateLocalEntry = local.CreateEntryAsync;
            GetLocalEntryError = () => local.LocalEntryError;
            _needsLocalEngine = () => local.NeedsLocalEngine;
        }
    }

    internal enum Source { Walftech, OpenLua, Remlua, Local }
    internal enum Result { Failed, Unavailable, Installed, Cancelled, TimedOut, ConnectionFailed, UnsupportedPackage }
    private sealed class Request(CancellationTokenSource cancel, bool fallbacks, Action<string>? report, bool localOnly)
    {
        public Task<State> Task { get; set; } = null!;
        public Task Previous { get; set; } = System.Threading.Tasks.Task.CompletedTask;
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasDownloadSlot { get; set; }
        public CancellationTokenSource Cancel { get; } = cancel;
        public bool Fallbacks { get; set; } = fallbacks;
        public bool LocalOnly { get; } = localOnly;
        public bool OpenOnly { get; init; }
        public List<Action<string>> Reports { get; } = report is null ? [] : [report];
    }
    internal Func<Source, long, Action<string>, CancellationToken, Task<Result>>? RunSource { get; set; }
    public Func<long, CancellationToken, Task<LocalPackageService.Entry>>? CreateLocalEntry { get; set; }
    public Func<long, CancellationToken, Task<string?>>? CreateLocalPackage { get; set; }

    public sealed record State(long AppId, bool Busy, bool Installed, string Message, string? Error = null);
    private readonly WebViewRuntimeService _runtime = new();
    private readonly object _gate = new();
    internal const int ParallelDownloads = 3;
    private readonly SemaphoreSlim _downloads = new(ParallelDownloads, ParallelDownloads);
    private Task _installTail = Task.CompletedTask;
    private ProviderBrowserSession? _browserSession;
    private bool _disposed;
    private readonly Dictionary<long, State> _states = new();
    private readonly Dictionary<long, Request> _active = new();
    private readonly HashSet<long> _openRequests = [];
    internal Func<long, Action<string>, CancellationToken, Task<bool>>? RunProvider { get; set; }
    public Func<string, CancellationToken, Task<bool>>? ImportPackage { get; set; }
    internal Func<string?>? GetLocalEntryError { get; set; }
    private readonly Func<bool>? _needsLocalEngine;
    public bool NeedsLocalEngine => _needsLocalEngine?.Invoke() == true;

    public State? GetState(long appId) { lock (_gate) return _states.GetValueOrDefault(appId); }
    public bool HasActiveRequests { get { lock (_gate) return _active.Count > 0; } }
    public IReadOnlyList<State> GetStates() { lock (_gate) return _states.Values.ToArray(); }

    public Task<State> InstallSavedAsync(string id, Action<string>? report = null)
    {
        var package = _savedPackages?.Read().SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("Saved package unavailable");
        return Enqueue(package.AppId, report, false, false, id);
    }

    public async Task<State> RetryDownloadAsync(long appId, Action<string>? report = null, CancellationToken ct = default, bool forceOpenLuaPack = false)
    {
        Task<State>? previous;
        bool open;
        lock (_gate)
        {
            open = forceOpenLuaPack || _openRequests.Contains(appId);
            previous = _active.GetValueOrDefault(appId)?.Task;
            if (_active.TryGetValue(appId, out var active)) active.Cancel.Cancel();
        }
        // Never overlap two provider windows for the same game. A non-responsive importer must
        // finish unwinding before a replacement request can touch its shared confirmation overlay.
        if (previous is not null) await previous.WaitAsync(TimeSpan.FromSeconds(15), ct);
        ct.ThrowIfCancellationRequested();
        return await (open ? DownloadOpenLuaPackAsync(appId, report) : DownloadAsync(appId, report, useFallbacks: true));
    }

    public Task<State> DownloadAsync(long appId, Action<string>? report = null, bool useFallbacks = false) =>
        Enqueue(appId, report, useFallbacks, localOnly: false);

    public Task<State> DownloadLocalAsync(long appId, Action<string>? report = null) =>
        _useOpenLuaPack?.Invoke() == true ? DownloadOpenLuaPackAsync(appId, report)
            : Enqueue(appId, report, useFallbacks: false, localOnly: true);

    public Task<State> DownloadOpenLuaPackAsync(long appId, Action<string>? report = null) =>
        Enqueue(appId, report, false, false, openOnly: true);

    private Task<State> Enqueue(long appId, Action<string>? report, bool useFallbacks, bool localOnly, string? savedId = null, bool openOnly = false)
    {
        if (appId is <= 0 or >= 2_000_000_000) throw new ArgumentOutOfRangeException(nameof(appId));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active.TryGetValue(appId, out var existing))
            {
                if (openOnly != existing.OpenOnly)
                    return Task.FromResult(new State(appId, false, false, Strings.Local_AddBusy, Strings.Local_AddBusy));
                if (localOnly && !existing.LocalOnly)
                    return Task.FromResult(new State(appId, false, false, Strings.Local_AddBusy, Strings.Local_AddBusy));
                existing.Fallbacks |= useFallbacks;
                if (report is not null) existing.Reports.Add(report);
                return existing.Task;
            }
            if (_active.Count >= 8) throw new InvalidOperationException(Strings.Add_Err_Generic);
            if (_states.Count >= 64)
                foreach (long old in _states.Keys.Where(id => !_active.ContainsKey(id)).Take(32).ToArray())
                {
                    _states.Remove(old);
                    _openRequests.Remove(old);
                }
            if (openOnly) _openRequests.Add(appId); else _openRequests.Remove(appId);
            _states[appId] = new State(appId, true, false, Strings.Walftech_Queued);
            var cancel = new CancellationTokenSource();
            var request = new Request(cancel, useFallbacks, report, localOnly) { OpenOnly = openOnly };
            request.Previous = _installTail.IsCompleted ? Task.CompletedTask : _installTail;
            // Keep earlier unfinished requests in the barrier even when a later request is cancelled.
            _installTail = Task.WhenAll(request.Previous, request.Completed.Task);
            request.Task = RunAsync(appId, cancel, localOnly, savedId, openOnly);
            _active.Add(appId, request);
            return request.Task;
        }
    }

    public void Cancel(long appId)
    {
        lock (_gate) if (_active.TryGetValue(appId, out var active)) active.Cancel.Cancel();
    }

    private async Task<State> RunAsync(long appId, CancellationTokenSource cancel, bool localOnly, string? savedId, bool openOnly)
    {
        await Task.Yield(); // register the active request before completion/cleanup can occur
        bool installed = false;
        string message = Strings.Walftech_Queued;
        string? error = null;
        State completedState = null!;
        Action<string>[] completedReports = [];
        void Update(string value)
        {
            message = value;
            Action<string>[] reports;
            lock (_gate)
            {
                _states[appId] = new State(appId, true, false, value);
                reports = _active[appId].Reports.ToArray();
            }
            Notify(reports, value);
            Changed?.Invoke();
        }
        try
        {
            Update(Strings.Walftech_Queued);
            await _downloads.WaitAsync(cancel.Token);
            lock (_gate) _active[appId].HasDownloadSlot = true;
            cancel.Token.ThrowIfCancellationRequested();
            Update(Strings.Common_Loading);
            installed = savedId is not null
                ? await _savedPackages!.InstallAsync(savedId, (path, token) => ImportInOrderAsync(appId, path, Update, token), cancel.Token)
                : openOnly ? await RunOpenLuaPackAsync(appId, Update, cancel.Token)
                : !localOnly && RunProvider is { } provider
                ? await provider(appId, Update, cancel.Token)
                : await RunChainAsync(appId, Update, cancel.Token, localOnly);
            if (savedId is not null) Update(installed ? Strings.Walftech_Installed : Strings.Add_Status_Cancelled);
            if (!installed) error = message;
        }
        catch (OperationCanceledException) { message = Strings.Add_Status_Cancelled; }
        catch (Exception ex)
        {
            error = message = Strings.Add_Err_Download;
            PluginLog.Log($"Walftech request: {ex.GetType().Name}");
        }
        finally
        {
            ReleaseDownloadSlot(appId);
            if (cancel.IsCancellationRequested && !installed) { message = Strings.Add_Status_Cancelled; error = null; }
            lock (_gate)
            {
                _states[appId] = completedState = new State(appId, false, installed, message, error);
                completedReports = _active[appId].Reports.ToArray();
                var completed = _active[appId];
                _active.Remove(appId);
                completed.Completed.TrySetResult();
            }
            cancel.Dispose();
        }
        Notify(completedReports, message);
        Changed?.Invoke();
        return completedState;
    }

    private void ReleaseDownloadSlot(long appId)
    {
        lock (_gate)
        {
            if (!_active[appId].HasDownloadSlot) return;
            _active[appId].HasDownloadSlot = false;
            _downloads.Release();
        }
    }

    internal async Task<bool> ImportInOrderAsync(long appId, string path, Action<string> report, CancellationToken ct)
    {
        Task previous;
        lock (_gate) previous = _active[appId].Previous;
        // A ready package must not occupy a browser slot while it waits for an earlier request.
        // Otherwise three ready packages could prevent that earlier request from ever starting.
        ReleaseDownloadSlot(appId);
        if (!previous.IsCompleted) report(Strings.Walftech_Queued);
        await previous.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        report(Strings.Downloads_Status_Installing);
        if (ImportPackage is not { } import) throw new InvalidOperationException();
        return await import(path, ct);
    }

    private static void Notify(IEnumerable<Action<string>> reports, string message)
    {
        foreach (var report in reports)
        {
            try { report(message); }
            catch (Exception ex) { PluginLog.Log($"Walftech progress listener: {ex.GetType().Name}"); }
        }
    }

    private async Task<bool> RunChainAsync(long appId, Action<string> report, CancellationToken ct, bool localOnly)
    {
        async Task<Result> Try(Source source)
        {
            ct.ThrowIfCancellationRequested();
            report(string.Format(Strings.Plugin_SourceTrying, source == Source.Local ? Strings.Plugin_LocalSource : source.ToString()));
            return RunSource is { } run
                ? await run(source, appId, value => report(source + " · " + value), ct)
                : source == Source.Local ? (localOnly ? await RunLocalEntryAsync(appId, report, ct) : await RunLocalAsync(appId, report, ct))
                : await RunWindowAsync(source, appId, value => report(source + " · " + value), ct);
        }
        bool offlineFallback;
        lock (_gate) offlineFallback = _active[appId].Fallbacks;
        if (localOnly || (Program.OfflineMode && offlineFallback))
        {
            Result local = await Try(Source.Local);
            if (local == Result.Cancelled) throw new OperationCanceledException();
            if (local == Result.Unavailable) report(Strings.Plugin_NoPackage);
            return local == Result.Installed;
        }
        Result result = await Try(Source.Walftech);
        if (result == Result.Cancelled) throw new OperationCanceledException();
        bool fallback;
        lock (_gate) fallback = _active[appId].Fallbacks;
        // Independent fallback is allowed for unavailable games or transport failures, never for
        // authorization, verification, quota rejection or a declined import.
        if (!fallback || result is not (Result.Unavailable or Result.TimedOut or Result.ConnectionFailed or Result.UnsupportedPackage))
            return result == Result.Installed;
        foreach (Source source in new[] { Source.OpenLua, Source.Remlua, Source.Local })
        {
            result = await Try(source);
            if (result == Result.Installed) return true;
            if (result == Result.Cancelled) throw new OperationCanceledException(); // never continue after declining an overwrite
        }
        report(Strings.Plugin_NoPackage);
        return false;
    }

    private async Task<Result> RunLocalEntryAsync(long appId, Action<string> report, CancellationToken ct)
    {
        if (CreateLocalEntry is not { } create || ImportPackage is null)
            throw new InvalidOperationException();
        if (GetLocalEntryError?.Invoke() is { } error) { report(error); return Result.Failed; }
        LocalPackageService.Entry entry = await create(appId, ct);
        bool installed = await DownloadedImportService.InstallDownloadedPackageAsync(entry.Path, appId,
            (path, token) => ImportInOrderAsync(appId, path, report, token), ct, _savedPackages, "Local");
        report(!installed ? Strings.Add_Status_Cancelled
            : entry.HasDepotData ? Strings.Plugin_LocalInstalled : Strings.Local_AddRegistered);
        return installed ? Result.Installed : Result.Cancelled;
    }

    private async Task<Result> RunLocalAsync(long appId, Action<string> report, CancellationToken ct)
    {
        if (CreateLocalPackage is not { } create || ImportPackage is null) return Result.Unavailable;
        string? path = await create(appId, ct);
        if (path is null) return Result.Unavailable;
        bool installed = await DownloadedImportService.InstallDownloadedPackageAsync(path, appId,
            (package, token) => ImportInOrderAsync(appId, package, report, token), ct, _savedPackages, "Local");
        report(installed ? Strings.Plugin_LocalInstalled : Strings.Add_Status_Cancelled);
        return installed ? Result.Installed : Result.Cancelled;
    }

    private async Task<bool> RunOpenLuaPackAsync(long appId, Action<string> report, CancellationToken ct)
    {
        if (Program.OfflineMode) { report(Strings.Connection_Offline); return false; }
        // Same live provider protocol as BetterPlugin; no local registration, vault or depotcache fallback.
        foreach (var source in new[] { Source.Walftech, Source.OpenLua, Source.Remlua })
        {
            ct.ThrowIfCancellationRequested();
            report("OpenLuaPack · " + source + " · " + Strings.Common_Loading);
            var result = RunSource is { } run ? await run(source, appId, report, ct)
                : await RunWindowAsync(source, appId, report, ct);
            if (result == Result.Installed) return true;
            if (result == Result.Cancelled) throw new OperationCanceledException();
            if (result == Result.Failed) return false; // verification/quota/authorization must not be bypassed
        }
        report(Strings.OpenLuaPack_NoCompletePackage);
        return false;
    }

    private async Task<Result> RunWindowAsync(Source source, long appId, Action<string> report, CancellationToken ct)
    {
        bool requireDepotData;
        lock (_gate) requireDepotData = _active[appId].OpenOnly;
        if (!await _runtime.EnsureAsync(report, ct)) return Result.Failed;
        var app = Application.Current ?? throw new InvalidOperationException();
        return await app.Dispatcher.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            // Tray-only startup has not shown MainWindow. WPF still needs its native
            // handle before it can own the background provider window.
            if (app.MainWindow is { } owner)
                new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
            var window = new WalftechDownloadWindow(appId, async (path, token) =>
            {
                return await ImportInOrderAsync(appId, path, report, token);
            }, report) { Owner = app.MainWindow, AllowSiteAdvertising = true, Provider = source,
                BrowserSession = _browserSession ??= new ProviderBrowserSession(), SavedPackages = _savedPackages,
                RequireDepotData = requireDepotData };
            using var registration = ct.Register(() => app.Dispatcher.BeginInvoke(() =>
            {
                if (!window.Completion.IsCompleted) window.Close();
            }));
            window.Show();
            await window.Completion;
            return window.Outcome;
        }).Task.Unwrap();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var request in _active.Values) request.Cancel.Cancel();
        }
        _browserSession?.Dispose();
    }
}
