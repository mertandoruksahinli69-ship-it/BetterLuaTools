using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using LuaToolsGui.Models;

namespace LuaToolsGui.Services;

public class AuthService : IDisposable
{
    private readonly string AuthFile;
    private readonly SettingsService _settings;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _signInLock = new(1, 1);
    private CancellationTokenSource? _signInCancellation;
    private DateTimeOffset _retryAfter;
    private bool _connectionFailed;

    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public AuthService(SettingsService settings) : this(settings,
        AppHttp.Create(TimeSpan.FromSeconds(15)), Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LuaToolsGui", "auth.dat")) { }

    internal AuthService(SettingsService settings, HttpClient http, string authFile)
    {
        _settings = settings;
        _http = http;
        AuthFile = authFile;
    }

    public string GuestName => _settings.GuestName;
    public string ConnectionStatus => Program.OfflineMode || !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()
        ? Resources.Strings.Connection_Offline
        : _connectionFailed ? Resources.Strings.Connection_Unavailable : Resources.Strings.Connection_Available;

    public void SaveGuestName(string name)
    {
        _settings.GuestName = name;
        AuthStateChanged?.Invoke();
    }

    public void ContinueAsGuest()
    {
        _signInCancellation?.Cancel();
        _settings.ContinueAsGuest = true;
        ClearSession();
        AuthStateChanged?.Invoke();
    }

    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAt;

    public string? DisplayName { get; private set; }
    public string? Email { get; private set; }
    public string? AvatarUrl { get; private set; }

    /// <summary>True when a real (Discord) account is signed in. Guests have no session.</summary>
    public bool IsSignedIn => _refreshToken is not null;

    /// <summary>True when browsing as a guest (no account signed in).</summary>
    public bool IsGuest => !IsSignedIn;

    /// <summary>True when the signed-in session is a Discord bot placeholder account
    /// (email @bot.lua.tools) rather than a full linked lua.tools account.</summary>
    public bool IsBotProvisioned =>
        IsSignedIn && Email?.EndsWith(AppConfig.BotAccountEmailDomain, StringComparison.OrdinalIgnoreCase) == true;

    public event Action? AuthStateChanged;

    // ── Session restore ─────────────────────────────────────────────

    /// <summary>
    /// Restore a persisted session if one exists. Guests have no session and simply
    /// browse with the public endpoints. Returns true when an account is signed in.
    /// </summary>
    public Task<bool> InitializeAsync()
    {
        // Restoration is local. Refresh only for a protected operation, never on startup.
        if (_settings.ContinueAsGuest) return Task.FromResult(false);
        StoredAuth? stored = LoadStored();
        if (stored is null || string.IsNullOrEmpty(stored.RefreshToken)) return Task.FromResult(false);

        _accessToken = stored.AccessToken;
        _refreshToken = stored.RefreshToken;
        _expiresAt = stored.ExpiresAt;
        DisplayName = stored.DisplayName;
        Email = stored.Email;
        AvatarUrl = stored.AvatarUrl;

        AuthStateChanged?.Invoke();
        return Task.FromResult(true);
    }

    // ── Interactive sign-in ─────────────────────────────────────────

    /// <summary>
    /// Full PKCE sign-in: opens Discord OAuth in the default browser and
    /// captures the redirect on a localhost listener.
    /// </summary>
    public async Task SignInAsync(CancellationToken ct = default)
    {
        if (!await _signInLock.WaitAsync(0, ct)) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _signInCancellation = cancellation;
        ct = cancellation.Token;
        try
        {
            if (Program.OfflineMode) throw new AuthException(Resources.Strings.Auth_Err_Connection);
            string verifier = CreateCodeVerifier();
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

            string authorizeUrl =
                $"{AppConfig.SupabaseUrl}/auth/v1/authorize?provider=discord" +
                $"&redirect_to={Uri.EscapeDataString(AppConfig.OAuthCallbackUrl)}" +
                $"&code_challenge={challenge}&code_challenge_method=s256";

            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{AppConfig.OAuthCallbackPort}/");
            listener.Start();

            Process.Start(new ProcessStartInfo(authorizeUrl) { UseShellExecute = true });

            string code;
            try
            {
                code = await WaitForCallbackAsync(listener, ct);
            }
            finally
            {
                listener.Stop();
            }

            var session = await ExchangeCodeAsync(code, verifier, ct);
            ct.ThrowIfCancellationRequested();
            ApplySession(session);
            AuthStateChanged?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { throw HandleFailure(ex); }
        finally { _signInCancellation = null; _signInLock.Release(); }
    }

    // ── Discord bot code sign-in ────────────────────────────────────

    /// <summary>
    /// Sign in with a 6-character Discord bot code (from <c>/login</c>): redeem it for a magic-link
    /// token, then verify that token into a real Supabase session. Single-use, 5-minute TTL.
    /// </summary>
    public async Task SignInWithCodeAsync(string code, CancellationToken ct = default)
    {
        if (!await _signInLock.WaitAsync(0, ct)) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _signInCancellation = cancellation;
        ct = cancellation.Token;
        try
        {
            // Step 1: redeem the code for a Supabase magic-link token hash. The code itself is the credential.
            using var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.ApiBaseUrl}/api/auth/code/redeem")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { code = code.Trim().ToUpperInvariant() }),
                    Encoding.UTF8, "application/json"),
            };

            using var redeemRes = await _http.SendAsync(redeemReq, ct);
            string redeemBody = await redeemRes.Content.ReadAsStringAsync(ct);
            if (!redeemRes.IsSuccessStatusCode)
                throw new AuthException(redeemRes.StatusCode switch
                {
                    HttpStatusCode.Gone => Resources.Strings.Settings_BotCode_Expired,
                    HttpStatusCode.NotFound => Resources.Strings.Settings_BotCode_Invalid,
                    HttpStatusCode.BadRequest => Resources.Strings.Settings_BotCode_Invalid,
                    _ => Resources.Strings.Settings_BotCode_ServerError,
                }, redeemRes.StatusCode);

            var redeem = JsonSerializer.Deserialize<CodeRedeemResponse>(redeemBody);
            if (redeem is null || string.IsNullOrEmpty(redeem.Token))
                throw new AuthException(Resources.Strings.Settings_BotCode_ServerError);

            // Step 2: verify the magic-link token hash into an access/refresh session.
            var session = await VerifyMagicTokenAsync(redeem.Token, ct);
            ct.ThrowIfCancellationRequested();
            ApplySession(session);
            AuthStateChanged?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { throw HandleFailure(ex); }
        finally { _signInCancellation = null; _signInLock.Release(); }
    }

    private async Task<SupabaseSession> VerifyMagicTokenAsync(string tokenHash, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.SupabaseUrl}/auth/v1/verify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { type = "magiclink", token_hash = tokenHash }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.SupabaseAnonKey);

        using var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException(Resources.Strings.Settings_BotCode_ServerError, res.StatusCode);

        return JsonSerializer.Deserialize<SupabaseSession>(body)
               ?? throw new AuthException(Resources.Strings.Settings_BotCode_ServerError);
    }

    private static async Task<string> WaitForCallbackAsync(HttpListener listener, CancellationToken ct)
    {
        // 5 minute window for the user to complete the browser flow
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        while (true)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AuthException(Resources.Strings.Auth_Err_Timeout);
            }

            string? code = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "").Get("code");
            string? error = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "").Get("error_description")
                ?? HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "").Get("error");

            if (code is null && error is null)
            {
                // Favicon or stray request: ignore and keep waiting
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            bool ok = code is not null;
            byte[] page = Encoding.UTF8.GetBytes(ResultPage(ok, error));
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = page.Length;
            await ctx.Response.OutputStream.WriteAsync(page, timeout.Token);
            ctx.Response.Close();

            if (!ok) throw new AuthException(error ?? "Sign-in was denied.");
            return code!;
        }
    }

    private async Task<SupabaseSession> ExchangeCodeAsync(string code, string verifier, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.SupabaseUrl}/auth/v1/token?grant_type=pkce")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { auth_code = code, code_verifier = verifier }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.SupabaseAnonKey);

        using var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException(body.Contains("Error creating flow state", StringComparison.OrdinalIgnoreCase)
                ? Resources.Strings.Auth_Err_Flow : Resources.Strings.Auth_Err_TokenExchangeEmpty, res.StatusCode);

        return JsonSerializer.Deserialize<SupabaseSession>(body)
               ?? throw new AuthException(Resources.Strings.Auth_Err_TokenExchangeEmpty);
    }

    // ── Token access / refresh ──────────────────────────────────────

    /// <summary>Returns a valid access token, refreshing first when close to expiry. Throws for guests.</summary>
    public async Task<string> GetValidAccessTokenAsync()
    {
        if (_refreshToken is null) throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);

        if (_expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            await _refreshLock.WaitAsync();
            try
            {
                if (_refreshToken is null) throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);
                if (_retryAfter > DateTimeOffset.UtcNow)
                    throw new AuthException(Resources.Strings.Auth_Err_Connection);
                if (_expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
                    await RefreshAsync();
            }
            catch (Exception ex)
            {
                if (ex is AuthException { Status: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                {
                    ClearSession();
                    AuthStateChanged?.Invoke();
                }
                else _retryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
                throw HandleFailure(ex);
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        return _accessToken!;
    }

    private async Task RefreshAsync()
    {
        string? refreshingToken = _refreshToken;
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.SupabaseUrl}/auth/v1/token?grant_type=refresh_token")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { refresh_token = _refreshToken }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.SupabaseAnonKey);

        using var res = await _http.SendAsync(req);
        string body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new AuthException(string.Format(Resources.Strings.Auth_Err_RefreshFailed, (int)res.StatusCode), res.StatusCode);

        var session = JsonSerializer.Deserialize<SupabaseSession>(body)
                      ?? throw new AuthException(Resources.Strings.Auth_Err_RefreshEmpty);
        if (_refreshToken != refreshingToken || _settings.ContinueAsGuest)
            throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);
        ApplySession(session);
        AuthStateChanged?.Invoke();
    }

    /// <summary>Sign out of the account and return to guest browsing (app stays usable).</summary>
    public void SignOut()
    {
        ContinueAsGuest();
    }

    // ── Internals ───────────────────────────────────────────────────

    private void ApplySession(SupabaseSession session)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken) || string.IsNullOrWhiteSpace(session.RefreshToken)
            || session.ExpiresIn <= 0)
            throw new AuthException(Resources.Strings.Auth_Err_TokenExchangeEmpty);
        _settings.ContinueAsGuest = false;
        _retryAfter = default;
        _connectionFailed = false;
        _accessToken = session.AccessToken;
        _refreshToken = session.RefreshToken;
        _expiresAt = DateTimeOffset.UtcNow.AddSeconds(session.ExpiresIn);

        if (session.User is not null)
        {
            var meta = session.User.Metadata;
            DisplayName = meta?.CustomClaims?.GlobalName ?? meta?.FullName ?? meta?.Name ?? session.User.Email;
            Email = session.User.Email;
            AvatarUrl = meta?.AvatarUrl;
        }

        SaveStored(new StoredAuth
        {
            RefreshToken = _refreshToken,
            AccessToken = _accessToken,
            ExpiresAt = _expiresAt,
            DisplayName = DisplayName,
            Email = Email,
            AvatarUrl = AvatarUrl,
        });
    }

    private void ClearSession()
    {
        _accessToken = null;
        _refreshToken = null;
        _expiresAt = default;
        DisplayName = Email = AvatarUrl = null;
        try { File.Delete(AuthFile); } catch { /* best effort */ }
    }

    private StoredAuth? LoadStored()
    {
        try
        {
            if (!File.Exists(AuthFile)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(AuthFile), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<StoredAuth>(plain);
        }
        catch
        {
            return null;
        }
    }

    private void SaveStored(StoredAuth auth)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
            byte[] enc = ProtectedData.Protect(
                JsonSerializer.SerializeToUtf8Bytes(auth), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(AuthFile + ".tmp", enc);
            File.Move(AuthFile + ".tmp", AuthFile, overwrite: true);
        }
        catch (Exception ex)
        {
            // Keep the in-memory session; never sleep on the UI thread for a locked token file.
            PluginLog.Log($"Auth persistence failed: {ex.GetType().Name}");
        }
    }

    private static string CreateCodeVerifier()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(48);
        return Base64Url(bytes);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string FriendlyError(Exception ex) => ex switch
    {
        AuthException { Status: HttpStatusCode.InternalServerError or HttpStatusCode.GatewayTimeout } auth =>
            string.Format(Resources.Strings.Auth_Err_Server, (int)auth.Status.Value),
        HttpRequestException { StatusCode: HttpStatusCode.InternalServerError or HttpStatusCode.GatewayTimeout } http =>
            string.Format(Resources.Strings.Auth_Err_Server, (int)http.StatusCode.Value),
        AuthException auth when auth.Message.Contains("Error creating flow state", StringComparison.OrdinalIgnoreCase) => Resources.Strings.Auth_Err_Flow,
        AuthException auth => auth.Message,
        OperationCanceledException => Resources.Strings.Auth_Err_Timeout,
        _ => Resources.Strings.Auth_Err_Connection,
    };

    private AuthException HandleFailure(Exception ex)
    {
        _connectionFailed = true;
        // Never log tokens, OAuth codes, URLs or server response bodies.
        PluginLog.Log($"Auth failure: {ex.GetType().Name}; status={(ex as AuthException)?.Status ?? (ex as HttpRequestException)?.StatusCode}");
        AuthStateChanged?.Invoke();
        return new AuthException(FriendlyError(ex), (ex as AuthException)?.Status ?? (ex as HttpRequestException)?.StatusCode);
    }

    public void Dispose()
    {
        _signInCancellation?.Cancel();
        _http.Dispose();
    }

    private static string ResultPage(bool ok, string? error) => $$"""
        <!doctype html>
        <html><head><meta charset="utf-8"><title>LuaTools</title>
        <style>
          body { background:#0b0b12; color:#e5e7eb; font-family:'Segoe UI',sans-serif;
                 display:flex; align-items:center; justify-content:center; height:100vh; margin:0; }
          .card { text-align:center; padding:2.5rem 3rem; background:#14141c;
                  border:1px solid rgba(255,255,255,.08); border-radius:14px; }
          h1 { font-size:1.3rem; margin:0 0 .5rem; color:{{(ok ? "#a78bfa" : "#f87171")}}; }
          p { color:#9ca3af; font-size:.95rem; margin:0; }
        </style></head>
        <body><div class="card">
          <h1>{{(ok ? "Signed in!" : "Sign-in failed")}}</h1>
          <p>{{(ok ? "You can close this tab and return to LuaTools." : WebUtility.HtmlEncode(error ?? "Please try again from the app."))}}</p>
        </div></body></html>
        """;
}

public class AuthException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}
