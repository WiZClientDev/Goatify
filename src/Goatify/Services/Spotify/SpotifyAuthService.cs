using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Goatify.Infrastructure;

namespace Goatify.Services.Spotify;

/// <summary>
/// Spotify Authorization Code flow with PKCE for a native desktop app.
/// Tokens are stored per Windows user with DPAPI and never written to settings or logs.
/// </summary>
public sealed class SpotifyAuthService : IDisposable
{
    public const string DefaultRedirectUri = "http://127.0.0.1:5543/callback";

    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const int LoopbackPort = 5543;
    private const string CallbackPath = "/callback";
    private const int AccessTokenSafetyMarginSeconds = 90;
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(3);

    private static readonly string[] ScopeList =
    {
        "user-read-playback-state",
        "user-modify-playback-state",
        "user-read-currently-playing",
        "user-read-private",
        "playlist-read-private",
        "playlist-read-collaborative",
        "user-library-read",
        "user-library-modify",
        "user-read-recently-played",
        "user-top-read",
        // Needed by the embedded Goatify engine (librespot) to stream audio inside the app.
        "streaming"
    };

    private static readonly byte[] SessionEntropy = Encoding.UTF8.GetBytes("Goatify.Spotify.Session.v1");
    private static readonly JsonSerializerOptions SessionJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SettingsService _settings;
    private readonly string _sessionPath;
    private readonly HttpClient _http;

    private readonly object _tokenGate = new();
    private readonly object _flowGate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _initGate = new(1, 1);

    private CancellationTokenSource? _flowCts;
    private string _sessionClientId = "";
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAtUtc = DateTimeOffset.MinValue;
    private string _grantedScope = "";
    private bool _initialized;
    private volatile bool _disposed;
    private volatile string? _lastError;

    public SpotifyAuthService(SettingsService settings, string dataDirectory)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("A data directory is required.", nameof(dataDirectory));

        Directory.CreateDirectory(dataDirectory);
        _sessionPath = Path.Combine(dataDirectory, "session.dat");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Goatify/1.0 (Windows desktop companion)");
    }

    public string RedirectUri => DefaultRedirectUri;

    public string? ClientId
    {
        get
        {
            var id = EffectiveClientId;
            return id.Length == 0 ? null : id;
        }
    }

    public bool IsAuthenticated
    {
        get
        {
            var clientId = EffectiveClientId;
            if (clientId.Length == 0) return false;
            lock (_tokenGate)
            {
                return !string.IsNullOrWhiteSpace(_refreshToken) &&
                       string.Equals(_sessionClientId, clientId, StringComparison.Ordinal);
            }
        }
    }

    public string? LastError
    {
        get => _lastError;
        private set => _lastError = value;
    }

    /// <summary>True when the current sign-in granted the streaming scope the embedded engine needs.</summary>
    public bool HasStreamingScope
    {
        get
        {
            lock (_tokenGate)
            {
                if (string.IsNullOrWhiteSpace(_grantedScope)) return false;
                return _grantedScope.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(s => string.Equals(s, "streaming", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    /// <summary>Raised when the signed-in state changes. May be raised on a background thread.</summary>
    public event EventHandler? AuthStateChanged;

    private string EffectiveClientId => NormalizeClientId(_settings.Settings.SpotifyClientId);

    /// <summary>Loads a protected session from disk. Safe to call more than once.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await Task.Run(LoadSessionFromDisk, ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <summary>
    /// Saves a new Client ID. Changing it discards tokens that belong to the old app.
    /// Invalid input is reported through <see cref="LastError"/> without throwing.
    /// </summary>
    public Task ConfigureClientIdAsync(string clientId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed) return Task.CompletedTask;

        var normalized = NormalizeClientId(clientId);
        if (!IsValidClientId(normalized))
        {
            LastError = "Enter a valid Spotify Client ID (letters and numbers only, no spaces).";
            return Task.CompletedTask;
        }

        var current = EffectiveClientId;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            LastError = null;
            return Task.CompletedTask;
        }

        CancelConnectFlow();
        _settings.Update(s => s.SpotifyClientId = normalized);
        ClearSession();
        LastError = null;
        RaiseAuthStateChanged();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens the Spotify consent page in the default browser and waits for the loopback callback.
    /// Returns true when an access and refresh token were stored.
    /// </summary>
    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;

        var clientId = EffectiveClientId;
        if (!IsValidClientId(clientId))
        {
            LastError = "Enter your Spotify Client ID first, then connect.";
            return false;
        }

        if (!_connectGate.Wait(0))
        {
            LastError = "A Spotify sign-in is already in progress. Finish it in your browser.";
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(SignInTimeout);
        lock (_flowGate)
        {
            _flowCts = linked;
        }

        TcpListener? listener = null;
        try
        {
            LastError = null;
            linked.Token.ThrowIfCancellationRequested();

            var verifier = CreateRandomToken(64);
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = CreateRandomToken(24);

            listener = new TcpListener(IPAddress.Loopback, LoopbackPort);
            listener.Start();

            var authorizeUrl = BuildAuthorizeUrl(clientId, state, challenge);
            OpenInBrowser(authorizeUrl);

            var callback = await WaitForCallbackAsync(listener, state, linked.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(callback.Error))
            {
                LastError = callback.Error;
                return false;
            }
            if (string.IsNullOrWhiteSpace(callback.Code))
            {
                LastError = "Spotify did not return an authorization code. Try connecting again.";
                return false;
            }

            var payload = await ExchangeCodeAsync(clientId, callback.Code, verifier, linked.Token).ConfigureAwait(false);
            if (payload == null) return false;

            if (!string.Equals(clientId, EffectiveClientId, StringComparison.Ordinal))
            {
                LastError = "The Spotify Client ID changed during sign-in. Try connecting again.";
                return false;
            }

            var refreshToken = payload.RefreshToken ?? "";
            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                LastError = "Spotify did not return a refresh token. Remove Goatify from your Spotify apps and try again.";
                return false;
            }

            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(payload.ExpiresIn > 0 ? payload.ExpiresIn : 3600);
            StoredSession snapshot;
            lock (_tokenGate)
            {
                _sessionClientId = clientId;
                _accessToken = payload.AccessToken;
                _refreshToken = refreshToken;
                _expiresAtUtc = expiresAt;
                _grantedScope = payload.Scope;
                snapshot = SnapshotLocked();
            }
            PersistSession(snapshot);

            LastError = null;
            Log.Info("Spotify account connected.");
            RaiseAuthStateChanged();
            return true;
        }
        catch (OperationCanceledException)
        {
            LastError = ct.IsCancellationRequested
                ? "Spotify sign-in was canceled."
                : "Spotify sign-in timed out. Try again when you are ready to finish in your browser.";
            return false;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            LastError = $"Port {LoopbackPort} is already in use. Close the app using it and try again.";
            Log.Warn("Spotify sign-in could not listen on the loopback port.", ex);
            return false;
        }
        catch (SocketException ex)
        {
            LastError = "Could not start the local sign-in listener. Try again.";
            Log.Warn("Spotify sign-in listener failed.", ex);
            return false;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("browser", StringComparison.OrdinalIgnoreCase))
        {
            LastError = "Could not open your web browser. Set a default browser and try again.";
            Log.Warn("Could not open the browser for Spotify sign-in.", ex);
            return false;
        }
        catch (HttpRequestException ex)
        {
            LastError = "Could not reach Spotify. Check your internet connection and try again.";
            Log.Warn("Spotify sign-in network error.", ex);
            return false;
        }
        catch (Exception ex)
        {
            LastError = "Spotify sign-in failed. Please try again.";
            Log.Error("Spotify sign-in failed.", ex);
            return false;
        }
        finally
        {
            try { listener?.Stop(); } catch { /* Listener may not have started. */ }
            lock (_flowGate)
            {
                if (ReferenceEquals(_flowCts, linked)) _flowCts = null;
            }
            try { _connectGate.Release(); } catch (ObjectDisposedException) { /* Shutting down. */ }
        }
    }

    public Task DisconnectAsync()
    {
        if (_disposed) return Task.CompletedTask;
        CancelConnectFlow();
        ClearSession();
        LastError = null;
        Log.Info("Spotify account disconnected.");
        RaiseAuthStateChanged();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns a valid access token, refreshing it when needed. Returns null when signed out
    /// or when the refresh token is no longer valid.
    /// </summary>
    public async Task<string?> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_disposed) return null;

        var clientId = EffectiveClientId;
        if (clientId.Length == 0) return null;

        DateTimeOffset observedExpiry;
        lock (_tokenGate)
        {
            if (!string.Equals(_sessionClientId, clientId, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(_refreshToken))
            {
                return null;
            }
            observedExpiry = _expiresAtUtc;
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_accessToken) &&
                _expiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(AccessTokenSafetyMarginSeconds))
            {
                return _accessToken;
            }
        }

        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string refreshToken;
            lock (_tokenGate)
            {
                if (!string.Equals(_sessionClientId, clientId, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(_refreshToken))
                {
                    return null;
                }

                // Another caller may have refreshed while this one waited for the gate.
                var refreshedByOther = _expiresAtUtc > observedExpiry.AddSeconds(1);
                if (!string.IsNullOrWhiteSpace(_accessToken) &&
                    _expiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(AccessTokenSafetyMarginSeconds) &&
                    (!forceRefresh || refreshedByOther))
                {
                    return _accessToken;
                }
                refreshToken = _refreshToken!;
            }

            var payload = await RefreshAccessTokenAsync(clientId, refreshToken, ct).ConfigureAwait(false);
            if (payload == null) return null;

            StoredSession snapshot;
            lock (_tokenGate)
            {
                if (!string.Equals(EffectiveClientId, clientId, StringComparison.Ordinal)) return null;
                _sessionClientId = clientId;
                _accessToken = payload.AccessToken;
                _refreshToken = string.IsNullOrWhiteSpace(payload.RefreshToken) ? refreshToken : payload.RefreshToken;
                _expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(payload.ExpiresIn > 0 ? payload.ExpiresIn : 3600);
                if (!string.IsNullOrWhiteSpace(payload.Scope)) _grantedScope = payload.Scope;
                snapshot = SnapshotLocked();
            }
            PersistSession(snapshot);
            return payload.AccessToken;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            LastError = "Could not reach Spotify to refresh the session. Check your connection.";
            Log.Warn("Spotify token refresh failed.", ex);
            return null;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    // ---------------------------------------------------------------------
    // Loopback callback server
    // ---------------------------------------------------------------------

    private static string BuildAuthorizeUrl(string clientId, string state, string challenge)
    {
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = DefaultRedirectUri,
            ["state"] = state,
            ["scope"] = string.Join(" ", ScopeList),
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge
        }.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

        return $"{AuthorizeEndpoint}?{query}";
    }

    private static void OpenInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Could not open your web browser.", ex);
        }
    }

    private sealed record CallbackResult(string? Code, string? Error);

    private static async Task<CallbackResult> WaitForCallbackAsync(
        TcpListener listener,
        string expectedState,
        CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();

            using var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            try
            {
                client.NoDelay = true;
                using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                clientCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var stream = client.GetStream();

                var request = await ReadHttpRequestAsync(stream, clientCts.Token).ConfigureAwait(false);
                var firstLineEnd = request.IndexOf("\r\n", StringComparison.Ordinal);
                var requestLine = firstLineEnd >= 0 ? request[..firstLineEnd] : request;
                var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 ||
                    !(parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase) ||
                      parts[0].Equals("HEAD", StringComparison.OrdinalIgnoreCase)))
                {
                    await SafeWriteResponseAsync(stream, 400, "Bad Request",
                        BuildHtmlPage("Bad request", "This page only accepts sign-in responses from Spotify.", false),
                        token).ConfigureAwait(false);
                    continue;
                }

                var target = parts[1];
                var queryIndex = target.IndexOf('?');
                var path = queryIndex >= 0 ? target[..queryIndex] : target;
                var query = queryIndex >= 0 ? target[(queryIndex + 1)..] : "";

                if (!string.Equals(path.TrimEnd('/'), CallbackPath, StringComparison.OrdinalIgnoreCase))
                {
                    await SafeWriteResponseAsync(stream, 404, "Not Found",
                        BuildHtmlPage("Not found", "This is the Goatify sign-in listener. Return to the app to continue.", false),
                        token).ConfigureAwait(false);
                    continue;
                }

                var parameters = ParseQueryString(query);

                if (parameters.TryGetValue("error", out var error) && !string.IsNullOrWhiteSpace(error))
                {
                    parameters.TryGetValue("error_description", out var description);
                    var message = BuildAuthorizationError(error, description);
                    await SafeWriteResponseAsync(stream, 200, "OK",
                        BuildHtmlPage("Sign-in was not completed", message, false), token).ConfigureAwait(false);
                    return new CallbackResult(null, message);
                }

                if (!parameters.TryGetValue("state", out var returnedState) ||
                    !FixedTimeEquals(returnedState, expectedState))
                {
                    await SafeWriteResponseAsync(stream, 400, "Bad Request",
                        BuildHtmlPage("Link not valid", "This sign-in response is not valid. Return to Goatify and try again.", false),
                        token).ConfigureAwait(false);
                    continue;
                }

                if (!parameters.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                {
                    const string message = "Spotify did not return an authorization code. Try connecting again.";
                    await SafeWriteResponseAsync(stream, 400, "Bad Request",
                        BuildHtmlPage("Sign-in was not completed", message, false), token).ConfigureAwait(false);
                    return new CallbackResult(null, message);
                }

                await SafeWriteResponseAsync(stream, 200, "OK",
                    BuildHtmlPage("Goatify is connected", "You can close this tab and return to Goatify. Your music is ready.", true),
                    token).ConfigureAwait(false);
                return new CallbackResult(code, null);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // A browser connection stalled; keep waiting for the real callback.
            }
            catch (IOException)
            {
                // The browser closed the connection early; keep waiting.
            }
            catch (SocketException)
            {
                // Connection reset by the browser; keep waiting.
            }
        }
    }

    private static async Task<string> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var builder = new StringBuilder();
        var total = 0;
        while (total < 16384)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
            total += read;
            if (builder.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        return builder.ToString();
    }

    private static async Task SafeWriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string html,
        CancellationToken ct)
    {
        try
        {
            var body = Encoding.UTF8.GetBytes(html);
            var headers =
                $"HTTP/1.1 {statusCode} {reason}\r\n" +
                "Content-Type: text/html; charset=utf-8\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: no-store\r\n" +
                "Referrer-Policy: no-referrer\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (IOException)
        {
            // The browser already has what it needs; the sign-in result is handled separately.
        }
        catch (SocketException)
        {
        }
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var rawKey = index >= 0 ? pair[..index] : pair;
            var rawValue = index >= 0 ? pair[(index + 1)..] : "";
            var key = DecodeQueryComponent(rawKey);
            var value = DecodeQueryComponent(rawValue);
            if (key.Length > 0) result[key] = value;
        }
        return result;
    }

    private static string DecodeQueryComponent(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch
        {
            return text;
        }
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string BuildAuthorizationError(string error, string? description)
    {
        if (string.Equals(error, "access_denied", StringComparison.OrdinalIgnoreCase))
            return "Spotify sign-in was canceled.";

        if (!string.IsNullOrWhiteSpace(description) &&
            description.Contains("redirect", StringComparison.OrdinalIgnoreCase))
        {
            return $"Spotify rejected the redirect URI. Add {DefaultRedirectUri} to your Spotify app's Redirect URIs, then try again.";
        }

        var detail = string.IsNullOrWhiteSpace(description) ? "" : $" {description.Trim()}";
        return $"Spotify did not authorize Goatify.{detail}";
    }

    private static string BuildHtmlPage(string title, string message, bool success)
    {
        var badge = success ? "Connected" : "Sign-in issue";
        var accent = success ? "#8B5CF6" : "#FF5C73";
        return CallbackPageTemplate
            .Replace("__TITLE__", WebUtility.HtmlEncode(title), StringComparison.Ordinal)
            .Replace("__MESSAGE__", WebUtility.HtmlEncode(message), StringComparison.Ordinal)
            .Replace("__BADGE__", WebUtility.HtmlEncode(badge), StringComparison.Ordinal)
            .Replace("__ACCENT__", accent, StringComparison.Ordinal);
    }

    private const string CallbackPageTemplate = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>__TITLE__ · Goatify</title>
          <style>
            * { box-sizing: border-box; }
            body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: radial-gradient(circle at 20% 10%, #2a1e55, #090b14 55%); color: #f5f7fc; font-family: "Segoe UI", system-ui, sans-serif; padding: 24px; }
            .card { width: min(480px, 100%); background: rgba(18, 22, 36, .92); border: 1px solid rgba(255,255,255,.12); border-radius: 24px; padding: 40px 36px; box-shadow: 0 30px 80px rgba(0,0,0,.45); text-align: center; }
            .logo { width: 64px; height: 64px; margin: 0 auto 24px; border-radius: 18px; background: linear-gradient(135deg, #7c3aed, #ec4899); display: flex; align-items: center; justify-content: center; gap: 4px; }
            .logo span { display: block; width: 5px; border-radius: 4px; background: #fff; }
            .logo span:nth-child(1) { height: 16px; } .logo span:nth-child(2) { height: 26px; } .logo span:nth-child(3) { height: 36px; } .logo span:nth-child(4) { height: 26px; } .logo span:nth-child(5) { height: 16px; }
            .badge { display: inline-block; padding: 6px 12px; border-radius: 999px; font-size: 12px; font-weight: 600; letter-spacing: .03em; color: #fff; background: color-mix(in srgb, __ACCENT__ 28%, transparent); border: 1px solid color-mix(in srgb, __ACCENT__ 60%, transparent); margin-bottom: 18px; }
            h1 { margin: 0 0 12px; font-size: 26px; line-height: 1.2; }
            p { margin: 0; color: #a8b1c5; font-size: 15px; line-height: 1.6; }
            .hint { margin-top: 24px; font-size: 12px; color: #727d94; }
          </style>
        </head>
        <body>
          <main class="card">
            <div class="logo" aria-hidden="true"><span></span><span></span><span></span><span></span><span></span></div>
            <div class="badge">__BADGE__</div>
            <h1>__TITLE__</h1>
            <p>__MESSAGE__</p>
            <p class="hint">Goatify for Spotify</p>
          </main>
        </body>
        </html>
        """;

    // ---------------------------------------------------------------------
    // Token endpoint
    // ---------------------------------------------------------------------

    private sealed class TokenPayload
    {
        public string AccessToken { get; init; } = "";
        public string? RefreshToken { get; init; }
        public int ExpiresIn { get; init; } = 3600;
        public string Scope { get; init; } = "";
    }

    private async Task<TokenPayload?> ExchangeCodeAsync(
        string clientId,
        string code,
        string verifier,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier
            })
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            LastError = MapTokenExchangeError((int)response.StatusCode, text);
            Log.Warn($"Spotify token exchange failed with HTTP {(int)response.StatusCode}.");
            return null;
        }

        var payload = ParseTokenPayload(text);
        if (payload == null || string.IsNullOrWhiteSpace(payload.AccessToken))
        {
            LastError = "Spotify returned an incomplete sign-in response. Try again.";
            return null;
        }
        return payload;
    }

    private async Task<TokenPayload?> RefreshAccessTokenAsync(string clientId, string refreshToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = clientId
            })
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var (error, _) = ParseTokenError(text);
            if ((int)response.StatusCode is 400 or 401 &&
                string.Equals(error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
            {
                ClearSession();
                LastError = "Your Spotify session expired. Reconnect your account in Settings.";
                Log.Info("Spotify refresh token was no longer valid; signed out.");
                RaiseAuthStateChanged();
                return null;
            }

            LastError = (int)response.StatusCode == 429
                ? "Spotify is busy right now. Wait a moment and try again."
                : "Could not refresh the Spotify session. Check your connection.";
            Log.Warn($"Spotify token refresh failed with HTTP {(int)response.StatusCode}.");
            return null;
        }

        var payload = ParseTokenPayload(text);
        if (payload == null || string.IsNullOrWhiteSpace(payload.AccessToken))
        {
            LastError = "Spotify returned an incomplete session refresh. Try again.";
            return null;
        }
        return payload;
    }

    private static TokenPayload? ParseTokenPayload(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var accessToken = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken)) return null;

            var refresh = GetString(root, "refresh_token");
            var expiresIn = GetInt(root, "expires_in");
            if (expiresIn <= 0) expiresIn = 3600;

            return new TokenPayload
            {
                AccessToken = accessToken,
                RefreshToken = string.IsNullOrWhiteSpace(refresh) ? null : refresh,
                ExpiresIn = expiresIn,
                Scope = GetString(root, "scope")
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (string Error, string Description) ParseTokenError(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ("", "");
            return (GetString(root, "error"), GetString(root, "error_description"));
        }
        catch (JsonException)
        {
            return ("", "");
        }
    }

    private static string MapTokenExchangeError(int statusCode, string body)
    {
        var (error, description) = ParseTokenError(body);
        var lowerDescription = description.ToLowerInvariant();

        if (lowerDescription.Contains("redirect"))
        {
            return $"Spotify rejected the redirect URI. Add {DefaultRedirectUri} to your Spotify app's Redirect URIs, then try again.";
        }
        if (string.Equals(error, "invalid_client", StringComparison.OrdinalIgnoreCase))
        {
            return "Spotify rejected the Client ID. Check that you copied it correctly.";
        }
        if (string.Equals(error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
        {
            return "The sign-in code expired or was already used. Try connecting again.";
        }
        if (statusCode == 429)
        {
            return "Spotify is busy right now. Wait a moment and try again.";
        }
        if (statusCode >= 500)
        {
            return "Spotify is having trouble right now. Try again in a moment.";
        }
        return "Spotify sign-in failed. Check your Client ID and redirect URI, then try again.";
    }

    private static string GetString(JsonElement obj, string property)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? "";
        }
        return "";
    }

    private static int GetInt(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return 0;
    }

    // ---------------------------------------------------------------------
    // Session persistence (DPAPI, current Windows user only)
    // ---------------------------------------------------------------------

    private sealed class StoredSession
    {
        public string ClientId { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public string Scope { get; set; } = "";
    }

    private StoredSession SnapshotLocked() => new()
    {
        ClientId = _sessionClientId,
        AccessToken = _accessToken ?? "",
        RefreshToken = _refreshToken ?? "",
        ExpiresAtUtc = _expiresAtUtc,
        Scope = _grantedScope
    };

    private void PersistSession(StoredSession session)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(session, SessionJsonOptions);
            var protectedBytes = ProtectedData.Protect(json, SessionEntropy, DataProtectionScope.CurrentUser);
            var temp = _sessionPath + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, _sessionPath, true);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not save the protected Spotify session.", ex);
        }
    }

    private void LoadSessionFromDisk()
    {
        if (!File.Exists(_sessionPath)) return;

        StoredSession? session;
        try
        {
            var protectedBytes = File.ReadAllBytes(_sessionPath);
            var json = ProtectedData.Unprotect(protectedBytes, SessionEntropy, DataProtectionScope.CurrentUser);
            session = JsonSerializer.Deserialize<StoredSession>(json, SessionJsonOptions);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Stored Spotify session could not be read; starting signed out.");
            TryDeleteSessionFile();
            return;
        }

        if (session == null || string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            TryDeleteSessionFile();
            return;
        }

        var clientId = EffectiveClientId;
        if (clientId.Length == 0 || !string.Equals(session.ClientId, clientId, StringComparison.Ordinal))
        {
            // Tokens belong to another Spotify app; they cannot be used with this Client ID.
            TryDeleteSessionFile();
            return;
        }

        lock (_tokenGate)
        {
            _sessionClientId = session.ClientId;
            _accessToken = session.AccessToken;
            _refreshToken = session.RefreshToken;
            _expiresAtUtc = session.ExpiresAtUtc;
            _grantedScope = session.Scope ?? "";
        }
    }

    private void ClearSession()
    {
        lock (_tokenGate)
        {
            _sessionClientId = "";
            _accessToken = null;
            _refreshToken = null;
            _expiresAtUtc = DateTimeOffset.MinValue;
            _grantedScope = "";
        }
        TryDeleteSessionFile();
    }

    private void TryDeleteSessionFile()
    {
        try
        {
            if (File.Exists(_sessionPath)) File.Delete(_sessionPath);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not delete the stored Spotify session file.", ex);
        }
    }

    private void CancelConnectFlow()
    {
        lock (_flowGate)
        {
            try { _flowCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void RaiseAuthStateChanged()
    {
        try
        {
            AuthStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Warn("A Spotify auth listener failed.", ex);
        }
    }

    // ---------------------------------------------------------------------
    // PKCE helpers
    // ---------------------------------------------------------------------

    private static string CreateRandomToken(int byteCount)
        => Base64Url(RandomNumberGenerator.GetBytes(byteCount));

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string NormalizeClientId(string? clientId)
        => (clientId ?? "").Trim();

    private static bool IsValidClientId(string clientId)
    {
        if (clientId.Length is < 8 or > 128) return false;
        foreach (var ch in clientId)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-' && ch != '_') return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelConnectFlow();
        _http.Dispose();
    }
}
