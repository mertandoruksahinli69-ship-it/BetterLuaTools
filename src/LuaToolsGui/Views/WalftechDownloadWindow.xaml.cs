using System.IO;
using System.Diagnostics;
using LuaToolsGui.Services.Downloads;
using System.Windows;
using System.Windows.Threading;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Strings = LuaToolsGui.Resources.Strings;

namespace LuaToolsGui.Views;

/// <summary>Runs the provider's normal web flow. No token fabrication, alternate download endpoint,
/// browser profile scraping, or external browser launch.</summary>
public partial class WalftechDownloadWindow : Window
{
    private readonly long _appId;
    private readonly Func<string, CancellationToken, Task<bool>> _install;
    private readonly Action<string> _report;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _startTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _deadline = new();
    internal enum Phase { Initializing, Connecting, Ready, Generating, Downloading }
    private Phase? _phase;
    internal Func<Phase, TimeSpan>? TimeoutOverride { get; init; }

    internal static TimeSpan PhaseTimeout(Phase phase, WalftechService.Source source) => TimeSpan.FromSeconds(phase switch
    {
        Phase.Initializing => 15,
        Phase.Connecting => 15,
        Phase.Ready => 25,
        Phase.Generating => source == WalftechService.Source.Walftech ? 35 : 90,
        _ => 30
    });

    private void SetPhase(Phase phase)
    {
        if (_phase is { } current && phase <= current) return;
        _phase = phase;
        _deadline.Stop();
        _deadline.Interval = TimeoutOverride?.Invoke(phase) ?? PhaseTimeout(phase, Provider);
        _deadline.Start();
    }

    private void SourceReady()
    {
        if (_shutdown.IsCancellationRequested || !IsSourceDocument(Browser.CoreWebView2.Source, Provider)) return;
        SetPhase(Phase.Ready);
        _startTimer.Start();
    }

    internal static WalftechService.Result HttpFailure(int status) =>
        status is 404 or 410 ? WalftechService.Result.Unavailable
            : status is 408 or 500 or 502 or 503 or 504 ? WalftechService.Result.ConnectionFailed : WalftechService.Result.Failed;

    internal static bool IsGeneratorRequest(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("walftech.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Equals("/gen_download.php", StringComparison.OrdinalIgnoreCase);
    private readonly Dictionary<CoreWebView2DownloadOperation, EventHandler<object>> _downloads = new();
    private readonly List<Window> _popups = new();
    private CoreWebView2Environment? _environment;
    private CoreWebView2ControllerOptions? _controllerOptions;
    private readonly Stopwatch _generationTime = new();
    private long _receivedBytes;
    private long _lastProgressAt;
    private bool _checkingStart;
    private bool _startRequested;
    private bool _installing;
    private int _startAttempts;
    public Task Completion => _closed.Task;
    public bool Succeeded => Outcome == WalftechService.Result.Installed;
    internal WalftechService.Result Outcome { get; private set; }
    internal WalftechService.Source Provider { get; init; }
    internal Action<CoreWebView2>? ConfigureBrowser { get; init; }
    internal string? UserDataFolder { get; init; }
    internal ProviderBrowserSession? BrowserSession { get; init; }
    internal DownloadedPackagesService? SavedPackages { get; init; }
    internal bool RequireDepotData { get; init; }
    internal bool AllowSiteAdvertising { get; init; }

    public WalftechDownloadWindow(long appId, Func<string, CancellationToken, Task<bool>> install, Action<string> report)
    {
        _appId = appId;
        _install = install;
        _report = report;
        InitializeComponent();
        _startTimer.Tick += TryStartDownload;
        _deadline.Tick += (_, _) =>
        {
            _deadline.Stop();
            Outcome = WalftechService.Result.TimedOut;
            Status(_phase is Phase.Initializing or Phase.Connecting or Phase.Ready
                ? Strings.Walftech_ConnectionTimedOut : Strings.Walftech_TimedOut);
            PluginLog.Log($"Provider timeout: {Provider}, stage={_phase}");
            Close();
        };
        // Native WebView2 HWNDs ignore WPF opacity. Start outside the desktop, then hide
        // the actual parent HWND before navigation; opacity is only an extra safeguard.
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = SystemParameters.VirtualScreenLeft - Width - 10000;
        Top = SystemParameters.VirtualScreenTop - Height - 10000;
        Loaded += async (_, _) => { Hide(); SetPhase(Phase.Initializing); await InitializeAsync(); };
        Closed += OnClosed;
    }

    private void Status(string text)
    {
        _report(text);
    }

    private async Task InitializeAsync()
    {
        if (Program.OfflineMode) { Status(Strings.Connection_Offline); Close(); return; }
        try
        {
            Status(Strings.Common_Loading);
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
            string profile = UserDataFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LuaToolsGui", "WalftechWebView");
            _environment = BrowserSession is { } session ? await session.EnvironmentAsync()
                : await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (_shutdown.IsCancellationRequested) return;
            _controllerOptions = _environment.CreateCoreWebView2ControllerOptions();
            _controllerOptions.ProfileName = "Request-" + Guid.NewGuid().ToString("N");
            _controllerOptions.IsInPrivateModeEnabled = true;
            await Browser.EnsureCoreWebView2Async(_environment, _controllerOptions);
            if (_shutdown.IsCancellationRequested) return;
            ConfigureBrowser?.Invoke(Browser.CoreWebView2);
            ConfigureAdBlocking(Browser.CoreWebView2);
            ConfigureBackgroundDialogs(Browser.CoreWebView2);
            if (Provider == WalftechService.Source.OpenLua)
                Browser.CoreWebView2.WebResourceResponseReceived += (_, response) =>
                {
                    if (Uri.TryCreate(response.Request.Uri, UriKind.Absolute, out var uri)
                        && uri.Scheme == Uri.UriSchemeHttps && uri.Host == "api.openlua.cloud"
                        && uri.AbsolutePath == $"/gameinfo/{_appId}" && response.Response.StatusCode == 404)
                    {
                        Outcome = WalftechService.Result.Unavailable;
                        Status(Strings.Walftech_Unavailable);
                        Dispatcher.BeginInvoke(Close);
                    }
                };
            Browser.CoreWebView2.DOMContentLoaded += (_, _) => SourceReady();
            if (Provider == WalftechService.Source.Walftech)
                Browser.CoreWebView2.WebResourceResponseReceived += (_, response) =>
                {
                    if (_shutdown.IsCancellationRequested || response.Response.StatusCode < 400
                        || !IsGeneratorRequest(response.Request.Uri)) return;
                    Outcome = HttpFailure(response.Response.StatusCode);
                    Status(Strings.Add_Err_Download);
                    Dispatcher.BeginInvoke(Close);
                };
            Browser.CoreWebView2.DownloadStarting += OnDownloadStarting;
            Browser.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            Browser.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess)
                {
                    // Navigating to an attachment aborts document navigation before DownloadStarting.
                    // Keep the client alive for that event; the deadline still bounds failed requests.
                    if (args.WebErrorStatus is CoreWebView2WebErrorStatus.ConnectionAborted
                        or CoreWebView2WebErrorStatus.OperationCanceled) return;
                    if (args.WebErrorStatus is CoreWebView2WebErrorStatus.Timeout
                        or CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.ConnectionReset
                        or CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.HostNameNotResolved)
                        Outcome = WalftechService.Result.ConnectionFailed;
                    Status(Strings.Add_Err_Download);
                    Close();
                    return;
                }
                if (args.HttpStatusCode >= 400)
                {
                    Outcome = HttpFailure(args.HttpStatusCode);
                    Status(Strings.Add_Err_Download); Close(); return;
                }
                SourceReady();
            };
            Browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!IsSourceNavigation(args.Uri, Provider)) args.Cancel = true;
            };
            SetPhase(Phase.Connecting);
            Status(Strings.Walftech_Connecting);
            Browser.Source = new Uri(SourceUrl(Provider, _appId));
        }
        catch (WebView2RuntimeNotFoundException) { Status(Strings.Walftech_RuntimeRequired); Close(); }
        catch (Exception ex)
        {
            if (!_shutdown.IsCancellationRequested) { Status(Strings.Add_Err_Download); Close(); }
            PluginLog.Log($"Walftech client initialization: {ex.GetType().Name}");
        }
    }

    internal static bool IsProviderDocument(string? source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("walftech.com", StringComparison.OrdinalIgnoreCase);

    internal static string SourceUrl(WalftechService.Source source, long appId) => source switch
    {
        WalftechService.Source.OpenLua => $"https://openlua.cloud/?app={appId}",
        WalftechService.Source.Remlua => "https://remlua.com/",
        _ => DownloadViewModel.WalftechUrl(appId)
    };

    internal static bool IsSourceDocument(string? address, WalftechService.Source source) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && (source switch
        {
            WalftechService.Source.OpenLua => uri.Host.Equals("openlua.cloud", StringComparison.OrdinalIgnoreCase),
            WalftechService.Source.Remlua => uri.Host.Equals("remlua.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("short.walftech.com", StringComparison.OrdinalIgnoreCase),
            _ => IsProviderDocument(address)
        });

    internal static bool IsSourceNavigation(string? address, WalftechService.Source source) =>
        IsSourceDocument(address, source) || (source == WalftechService.Source.OpenLua
            && address?.StartsWith("blob:", StringComparison.Ordinal) == true
            && IsSourceDocument(address[5..], source));

    private static readonly string[] AdHosts =
    ["al5sm.com", "omg10.com", "juvenilechoice.com", "doubleclick.net", "googlesyndication.com",
     "popads.net", "popcash.net", "adsterra.com", "monetag.com"];

    internal static bool IsAdvertisement(string? address, CoreWebView2WebResourceContext context)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
        string host = uri.Host;
        bool Matches(string domain) => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        if (AdHosts.Any(Matches)) return true;
        // Foreign embedded pages are not required for generation. Leave actual provider and
        // Cloudflare verification frames intact, along with normal CDN scripts/images/fonts.
        return context == CoreWebView2WebResourceContext.Document
            && uri.Scheme is "http" or "https" && !Matches("walftech.com") && !Matches("challenges.cloudflare.com");
    }

    internal static bool IsBackgroundNavigationAllowed(string? address, bool allowAdvertising) =>
        IsProviderDocument(address) || address == "about:blank" || (allowAdvertising
        && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && AdHosts.Any(host => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)));

    internal static bool ShouldBlockResource(string? address, CoreWebView2WebResourceContext context, bool allowAdvertising) =>
        IsAdvertisement(address, context) && !(allowAdvertising && IsBackgroundNavigationAllowed(address, true));

    private void ConfigureAdBlocking(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (!IsSourceDocument(args.Request.Uri, Provider) && ShouldBlockResource(args.Request.Uri, args.ResourceContext, AllowSiteAdvertising))
                args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked advertisement", "Content-Length: 0");
        };
    }

    private void ConfigureBackgroundDialogs(CoreWebView2 core)
    {
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        core.ScriptDialogOpening += (_, _) =>
        {
            // A dialog signals that the provider needs attention; do not answer its verification.
            Status(Strings.Walftech_VerificationRequired);
            Dispatcher.BeginInvoke(Close);
        };
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.ProcessFailed += (_, _) => { Status(Strings.Add_Err_Download); Dispatcher.BeginInvoke(Close); };
    }

    private async void TryStartDownload(object? sender, EventArgs args)
    {
        if (_checkingStart || _installing || _downloads.Count > 0) return;
        if (!_startRequested && ++_startAttempts > 30) { _startTimer.Stop(); Status(Strings.Walftech_VerificationRequired); Close(); return; }
        _checkingStart = true;
        try
        {
            // Invoke the same visible button a user would use. All provider checks, popup handling,
            // session cookies and server authorization remain in the provider's own JavaScript.
            string result = await Browser.ExecuteScriptAsync(BuildSourceScript(Provider, _appId, _startRequested));
            if (_shutdown.IsCancellationRequested) return;
            if (result == "\"blocked\"") { Status(Strings.Walftech_DownloadBlocked); Close(); }
            else if (result == "\"unavailable\"") { Outcome = WalftechService.Result.Unavailable; Status(Strings.Walftech_Unavailable); Close(); }
            else if (result == "\"invalid\"") { Status(Strings.Guest_AppIdRequired); Close(); }
            else if (result == "\"verification\"" && _startAttempts >= 20)
            { Status(Strings.Walftech_VerificationRequired); Close(); }
            else if (result == "true") { _startRequested = true; _generationTime.Restart(); SetPhase(Phase.Generating); }
            if (_startRequested && !_shutdown.IsCancellationRequested && _downloads.Count == 0 && !_installing)
                Status(string.Format(Strings.Walftech_Generating, (int)_generationTime.Elapsed.TotalSeconds));
        }
        catch { _startTimer.Stop(); if (!_shutdown.IsCancellationRequested) { Status(Strings.Add_Err_Download); Close(); } }
        finally { _checkingStart = false; }
    }

    internal static string BuildStartScript(long appId, bool requested) => $$"""
        (() => {
          if (location.origin !== 'https://walftech.com' || !location.pathname.endsWith('/generator.html')) return false;
          const visible = id => {
            const el = document.getElementById(id);
            if (!el) return false;
            const css = getComputedStyle(el);
            return css.display !== 'none' && css.visibility !== 'hidden' && el.getClientRects().length > 0;
          };
          if (visible('unavailable-modal')) return 'unavailable';
          if (visible('no-gameid-modal')) return 'invalid';
          const pageText = (document.body?.innerText || '').toLowerCase().replace(/\s+/g, ' ');
          if (pageText.includes('ad blocker detected') ||
              (pageText.includes('download blocked') && pageText.includes('ad blocker'))) return 'blocked';
          if ({{(requested ? "true" : "false")}}) return 'waiting';
          const input = document.getElementById('appid-input');
          const button = document.getElementById('submit-button');
          if (!input || !button) return false;
          if (input.value.trim() !== '{{appId}}') {
            input.value = '{{appId}}';
            input.dispatchEvent(new Event('input', {bubbles:true}));
            input.dispatchEvent(new Event('change', {bubbles:true}));
            return false;
          }
          if (button.disabled) return false;
          button.click();
          return true;
        })()
        """;

    internal static string BuildSourceScript(WalftechService.Source source, long appId, bool requested)
    {
        if (source == WalftechService.Source.Walftech) return BuildStartScript(appId, requested);
        if (source == WalftechService.Source.Remlua) return $$"""
            (() => {
              if (location.origin !== 'https://remlua.com') return false;
              const status = document.getElementById('status-msg');
              if (status?.classList.contains('status-error') && status.innerText.trim()) return 'unavailable';
              if ({{(requested ? "true" : "false")}}) return 'waiting';
              const input = document.getElementById('game-id');
              const button = document.getElementById('download-btn');
              if (!input || !button || button.disabled) return false;
              input.value = '{{appId}}';
              input.dispatchEvent(new Event('input', {bubbles:true}));
              button.click();
              return true;
            })()
            """;
        return $$"""
            (() => {
              if (location.origin !== 'https://openlua.cloud') return false;
              const buttons = Array.from(document.querySelectorAll('button')).filter(x=>x.getClientRects().length);
              const text = (document.body?.innerText || '').toLowerCase();
              if (text.includes('welcome to openlua.cloud')) {
                buttons.find(x=>x.innerText.trim()==='Close')?.click(); return false;
              }
              // The public site's tutorial confirmation calls only its tutorial skip()/complete().
              // Scope the click to that exact heading and explanatory paragraph, never verification UI.
              const tutorial = Array.from(document.querySelectorAll('h3'))
                .find(x=>x.innerText.trim()==='Skip tutorial?')?.parentElement?.parentElement;
              if (tutorial?.innerText.includes("If you're new to SteamTools")) {
                const confirm = Array.from(tutorial.querySelectorAll('button')).find(x=>x.innerText.trim()==='Skip anyway');
                if (confirm && !confirm.disabled) { confirm.click(); return false; }
              }
              const adContinue = buttons.find(x=>x.innerText.trim()==='Continue with ad' && !x.disabled);
              if (text.includes('watch an ad to download') && adContinue) { adContinue.click(); return 'waiting'; }
              const skip = buttons.find(x=>x.innerText.trim()==='Skip tutorial');
              if (skip) { skip.click(); return false; }
              if (text.includes('this game is not available for download') ||
                  text.includes('is currently not available on here') ||
                  text.includes("this game hasn't been released yet") ||
                  text.includes('no games found') || text.includes('file not found')) return 'unavailable';
              if (text.includes('download limit reached') || text.includes('sign in to continue') ||
                  text.includes('complete verification')) return 'verification';
              if ({{(requested ? "true" : "false")}}) return 'waiting';
              const button = buttons.find(x=>/^(Download|Download \.lua)$/i.test(x.innerText.trim()));
              if (!button || button.disabled) return false;
              button.click();
              return true;
            })()
            """;
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        // Keep the site's normal popup context hidden. Navigation stays within the provider
        // and explicitly allowed HTTPS advertising hosts; site tokens and checks are unchanged.
        using var deferral = args.GetDeferral();
        args.Handled = true;
        if (_popups.Count >= 3 || _shutdown.IsCancellationRequested) return;
        WebView2? popupBrowser = null;
        Window? popup = null;
        try
        {
            popupBrowser = new WebView2();
            popup = new Window { Title = "Walftech", Owner = this, Width = 900, Height = 650,
                ShowInTaskbar = false, ShowActivated = false, Opacity = 0, WindowStyle = WindowStyle.None,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = Left, Top = Top,
                Content = popupBrowser };
            _popups.Add(popup);
            popup.Show();
            popup.Hide();
            await popupBrowser.EnsureCoreWebView2Async(_environment, _controllerOptions);
            if (_shutdown.IsCancellationRequested) { popup.Close(); return; }
            ConfigureBrowser?.Invoke(popupBrowser.CoreWebView2);
            if (Provider == WalftechService.Source.Remlua)
                popupBrowser.CoreWebView2.DownloadStarting += (sender, download) =>
                {
                    if (sender is CoreWebView2 core && IsSourceDocument(core.Source, Provider))
                        OnDownloadStarting(sender, download);
                    else download.Cancel = true;
                };
            else popupBrowser.CoreWebView2.DownloadStarting += (_, download) => download.Cancel = true;
            ConfigureAdBlocking(popupBrowser.CoreWebView2);
            popupBrowser.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            popupBrowser.CoreWebView2.NavigationStarting += (_, navigation) =>
            {
                if (!IsSourceNavigation(navigation.Uri, Provider) && !IsBackgroundNavigationAllowed(navigation.Uri, AllowSiteAdvertising)) navigation.Cancel = true;
            };
            ConfigureBackgroundDialogs(popupBrowser.CoreWebView2);
            popupBrowser.CoreWebView2.WindowCloseRequested += (_, _) => popup.Close();
            args.NewWindow = popupBrowser.CoreWebView2;
            var ownedBrowser = popupBrowser;
            var ownedPopup = popup;
            popup.Closed += (_, _) => { _popups.Remove(ownedPopup); ownedBrowser.Dispose(); };
        }
        catch
        {
            popup?.Close();
            popupBrowser?.Dispose();
            if (!_shutdown.IsCancellationRequested) Status(Strings.Walftech_ClientHint);
        }
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        string extension = Path.GetExtension(args.ResultFilePath).ToLowerInvariant();
        if (_installing || _downloads.Count > 0 || sender is not CoreWebView2 core
            || !IsSourceDocument(core.Source, Provider)
            || (extension != ".zip" && !(Provider == WalftechService.Source.OpenLua && extension == ".lua")))
        {
            args.Cancel = true;
            Status(Strings.Walftech_InvalidPackage);
            Dispatcher.BeginInvoke(Close);
            return;
        }
        try
        {
            string directory = Path.Combine(Path.GetTempPath(), "LuaToolsGui", "downloads", Provider.ToString().ToLowerInvariant(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"{_appId}{extension}");
            args.ResultFilePath = path;
            args.Handled = true;
            var operation = args.DownloadOperation;
            EventHandler<object> handler = (_, _) => DownloadStateChanged(operation, path);
            _downloads.Add(operation, handler);
            operation.StateChanged += handler;
            operation.BytesReceivedChanged += OnDownloadProgress;
            _receivedBytes = -1;
            _lastProgressAt = 0;
            _startTimer.Stop();
            SetPhase(Phase.Downloading);
            OnDownloadProgress(operation, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            Status(Strings.Add_Err_Download);
            PluginLog.Log($"Walftech download setup: {ex.GetType().Name}");
            Dispatcher.BeginInvoke(Close);
        }
    }

    private void OnDownloadProgress(object? sender, object args)
    {
        if (sender is not CoreWebView2DownloadOperation operation || _shutdown.IsCancellationRequested) return;
        long received = operation.BytesReceived;
        if (received > _receivedBytes)
        {
            _receivedBytes = received;
            // Timeout measures inactivity, so a slow but progressing transfer is allowed to finish.
            _deadline.Stop();
            _deadline.Start();
        }
        long now = Environment.TickCount64;
        if (_lastProgressAt != 0 && now - _lastProgressAt < 500) return;
        _lastProgressAt = now;
        string size = ByteFormat.Size(received);
        if (operation.TotalBytesToReceive is > 0 and var total) size += " / " + ByteFormat.Size((long)Math.Min(total, (ulong)long.MaxValue));
        Status(Strings.Downloads_Status_Downloading + " · " + size);
    }

    private async void DownloadStateChanged(CoreWebView2DownloadOperation operation, string path)
    {
        if (operation.State == CoreWebView2DownloadState.InProgress) return;
        if (!_downloads.Remove(operation, out var handler)) return;
        operation.StateChanged -= handler;
        operation.BytesReceivedChanged -= OnDownloadProgress;
        _deadline.Stop();
        if (operation.State != CoreWebView2DownloadState.Completed)
        {
            Status(Strings.Add_Err_Download);
            try { File.Delete(path); } catch { }
            Close();
            return;
        }
        _installing = true;
        try
        {
            Status(Strings.Downloads_Status_Installing);
            Hide(); // the main page owns the existing overwrite-confirmation overlay
            string package = RequireDepotData
                ? await OpenLuaPackService.CreateFromDownloadAsync(path, _appId, _shutdown.Token) : path;
            bool installed = await DownloadedImportService.InstallDownloadedPackageAsync(package, _appId, _install,
                _shutdown.Token, SavedPackages, RequireDepotData ? "OpenLuaPack" : Provider.ToString());
            if (installed && package != path) { try { File.Delete(path); } catch (IOException) { } }
            if (installed) { Outcome = WalftechService.Result.Installed; Status(Strings.Walftech_Installed); Close(); }
            else { Outcome = WalftechService.Result.Cancelled; Status(Strings.Add_Status_Cancelled); Close(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_shutdown.IsCancellationRequested)
            {
                if (ex is InvalidDataException) Outcome = WalftechService.Result.UnsupportedPackage;
                Status(ex is InvalidDataException ? Strings.Walftech_InvalidPackage : Strings.Add_Err_Download);
                Close();
            }
            PluginLog.Log($"Walftech import: {ex.GetType().Name}");
        }
        finally
        {
            _installing = false;
            // Cancellation may close the window while an import is still unwinding. Do not let
            // the next request enter the shared installer until this callback has actually ended.
            if (_shutdown.IsCancellationRequested) _closed.TrySetResult();
        }
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        _shutdown.Cancel();
        _startTimer.Stop();
        _deadline.Stop();
        foreach (var (operation, handler) in _downloads)
        {
            operation.StateChanged -= handler;
            operation.BytesReceivedChanged -= OnDownloadProgress;
            try { operation.Cancel(); } catch { }
        }
        _downloads.Clear();
        foreach (var popup in _popups.ToArray()) popup.Close();
        Browser.Dispose();
        if (!_installing) _closed.TrySetResult();
    }
}
