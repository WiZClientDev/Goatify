using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Goatify.Infrastructure;

namespace Goatify.Services.Spotify;

/// <summary>Pairing code shown to the user while Spotify waits for approval.</summary>
public sealed record SpotifyPairingInfo(string Code, string VerificationUrl, DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Spotify sign-in for Goatify. Two grants are kept for the account:
/// 1. The player link uses Spotify's desktop client ID through the device pairing flow
///    (short code at spotify.com/pair). Its token signs the embedded librespot engine in.
///    Spotify does not let this identity call the Web API (every call answers 429).
/// 2. The library grant uses the user's own free Spotify app Client ID with the
///    Authorization Code + PKCE flow in the browser. Its token reads the profile,
///    playlists, liked songs and playback state, and sends player commands.
/// Tokens are stored per Windows user with DPAPI and never written to settings or logs.
/// </summary>
public sealed class SpotifyAuthService : IDisposable
{
    // librespot's desktop client ID. Since August 2026 Spotify only accepts
    // playback credentials that are minted with this client ID, so Goatify pairs
    // through it instead of a personal Developer app Client ID.
    public const string DesktopClientId = "65b708073fc0480ea92a077233ca87bd";

    private const string DeviceAuthorizeEndpoint = "https://accounts.spotify.com/oauth2/device/authorize";
    private const string PairingPage = "https://spotify.com/pair";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";

    /// <summary>Fixed loopback port for the library login. The user's Spotify app lists this redirect URI.</summary>
    public const int WebRedirectPort = 8989;
    public const string RedirectPath = "/login";
    public static string WebRedirectUri => $"http://127.0.0.1:{WebRedirectPort}{RedirectPath}";

    /// <summary>Permissions for the user's own Spotify app (Web API only; no streaming scope).</summary>
    private static readonly string[] ApiScopeList =
    {
        "user-read-private",
        "user-read-playback-state",
        "user-modify-playback-state",
        "user-read-currently-playing",
        "playlist-read-private",
        "playlist-read-collaborative",
        "user-library-read",
        "user-library-modify",
        "user-read-recently-played",
        "user-top-read"
    };
    private const string DeviceGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private const int AccessTokenSafetyMarginSeconds = 90;
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(10);

    private static readonly string[] ScopeList =
    {
        "streaming",
        "user-read-playback-state",
        "user-modify-playback-state",
        "user-read-currently-playing",
        "user-read-private",
        "playlist-read-private",
        "playlist-read-collaborative",
        "user-library-read",
        "user-library-modify",
        "user-read-recently-played",
        "user-top-read"
    };

    private static readonly byte[] SessionEntropy = System.Text.Encoding.UTF8.GetBytes("Goatify.Spotify.Session.v1");
    private static readonly JsonSerializerOptions SessionJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object _persistLock = new();
    private readonly string _sessionPath;
    private readonly HttpClient _http;

    private readonly object _tokenGate = new();
    private readonly object _flowGate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _apiRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _initGate = new(1, 1);

    private CancellationTokenSource? _flowCts;
    private string _sessionClientId = "";
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAtUtc = DateTimeOffset.MinValue;
    private string _grantedScope = "";
    private string _apiClientId = "";
    private string? _apiAccessToken;
    private string? _apiRefreshToken;
    private DateTimeOffset _apiExpiresAtUtc = DateTimeOffset.MinValue;
    private string _apiScope = "";
    private bool _initialized;
    private volatile bool _disposed;
    private volatile string? _lastError;
    private volatile SpotifyPairingInfo? _pairing;
    private volatile bool _userCanceled;

    public SpotifyAuthService(SettingsService settings, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("A data directory is required.", nameof(dataDirectory));

        Directory.CreateDirectory(dataDirectory);
        _sessionPath = Path.Combine(dataDirectory, "session.dat");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Goatify/2.1 (Windows desktop player)");
    }

    public string ClientId => DesktopClientId;

    /// <summary>True when the player link (desktop grant) is stored. Needed to stream audio.</summary>
    public bool IsAuthenticated
    {
        get
        {
            lock (_tokenGate)
            {
                return PlaybackConnectedLocked();
            }
        }
    }

    /// <summary>True when the library grant (Web API) from the user's own Spotify app is stored.</summary>
    public bool HasApiAccess
    {
        get
        {
            lock (_tokenGate)
            {
                return ApiConnectedLocked();
            }
        }
    }

    /// <summary>True when the player link and the library grant are both ready.</summary>
    public bool IsFullyConnected => IsAuthenticated && HasApiAccess;

    /// <summary>True when the player is linked but the library login is still missing.</summary>
    public bool NeedsLibraryLogin => IsAuthenticated && !HasApiAccess;

    /// <summary>A Spotify Client ID is 32 hexadecimal characters.</summary>
    public static bool LooksLikeClientId(string? id)
    {
        var value = (id ?? "").Trim();
        if (value.Length != 32) return false;
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    public string? LastError
    {
        get => _lastError;
        private set => _lastError = value;
    }

    /// <summary>The code currently shown while waiting for pairing, or null when idle.</summary>
    public SpotifyPairingInfo? Pairing => _pairing;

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

    /// <summary>Raised with the pairing code when Spotify is ready for the user to approve. May be raised on a background thread.</summary>
    public event EventHandler<SpotifyPairingInfo>? PairingStarted;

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
    /// Starts the pairing flow: requests a code, opens spotify.com/pair in the browser,
    /// and waits until the user approves or the code expires. Returns true when tokens were stored.
    /// </summary>
    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;

        if (!_connectGate.Wait(0))
        {
            LastError = "A Spotify sign-in is already in progress. Finish it in your browser.";
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(SignInTimeout);
        lock (_flowGate)
        {
            _userCanceled = false;
            _flowCts = linked;
        }

        try
        {
            LastError = null;
            linked.Token.ThrowIfCancellationRequested();

            var device = await RequestDeviceCodeAsync(linked.Token).ConfigureAwait(false);
            var info = new SpotifyPairingInfo(
                device.UserCode,
                device.VerificationUrl,
                DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(device.ExpiresIn, 60, 900)));
            _pairing = info;
            RaisePairingStarted(info);
            TryOpenUrl(device.VerificationUrl);

            var intervalMs = Math.Clamp(device.Interval, 5, 30) * 1000;
            var expiresAt = info.ExpiresAtUtc;
            var transientFailures = 0;

            while (true)
            {
                await Task.Delay(intervalMs, linked.Token).ConfigureAwait(false);
                if (DateTimeOffset.UtcNow >= expiresAt)
                {
                    LastError = "The pairing code expired. Press Connect to get a new code.";
                    return false;
                }

                PollResult result;
                try
                {
                    result = await PollTokenAsync(device.DeviceCode, linked.Token).ConfigureAwait(false);
                    transientFailures = 0;
                }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    // A single HTTP timeout is not fatal; keep polling a few times before giving up.
                    transientFailures++;
                    Log.Warn($"Spotify pairing poll failed ({transientFailures}).", ex);
                    if (transientFailures >= 3)
                    {
                        LastError = "Could not reach Spotify to finish sign-in. Check your connection and try again.";
                        return false;
                    }
                    continue;
                }

                if (result.Payload != null)
                {
                    var payload = result.Payload;
                    if (string.IsNullOrWhiteSpace(payload.RefreshToken))
                    {
                        LastError = "Spotify did not return a refresh token. Try connecting again.";
                        return false;
                    }

                    var expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(payload.ExpiresIn > 0 ? payload.ExpiresIn : 3600);
                    StoredSession snapshot;
                    lock (_tokenGate)
                    {
                        _sessionClientId = DesktopClientId;
                        _accessToken = payload.AccessToken;
                        _refreshToken = payload.RefreshToken;
                        _expiresAtUtc = expiresAtUtc;
                        _grantedScope = payload.Scope;
                        snapshot = SnapshotLocked();
                    }
                    PersistSession(snapshot);

                    LastError = null;
                    Log.Info("Spotify account connected.");
                    RaiseAuthStateChanged();
                    return true;
                }

                if (result.SlowDown)
                {
                    intervalMs = Math.Min(intervalMs + 5000, 30000);
                    continue;
                }
                if (result.Pending) continue;

                LastError = result.Error ?? "Spotify sign-in did not complete. Try again.";
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            LastError = _userCanceled || ct.IsCancellationRequested
                ? "Spotify sign-in was canceled."
                : "Spotify sign-in timed out. Press Connect to try again.";
            return false;
        }
        catch (SpotifyPairingException ex)
        {
            LastError = ex.Message;
            Log.Warn("Spotify pairing request failed.", ex);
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
            _pairing = null;
            lock (_flowGate)
            {
                if (ReferenceEquals(_flowCts, linked)) _flowCts = null;
            }
            try { _connectGate.Release(); } catch (ObjectDisposedException) { /* Shutting down. */ }
        }
    }

    /// <summary>Stops an in-progress pairing flow.</summary>
    public void CancelConnect()
    {
        lock (_flowGate)
        {
            _userCanceled = true;
            try { _flowCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public Task DisconnectAsync()
    {
        if (_disposed) return Task.CompletedTask;
        CancelConnect();
        ClearSession();
        LastError = null;
        Log.Info("Spotify account disconnected.");
        RaiseAuthStateChanged();
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------------
    // Library login (Authorization Code + PKCE in the browser)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Connects the library (Web API) with the Authorization Code + PKCE flow in the user's
    /// browser. The user pastes the Client ID of their own free Spotify app, which lists
    /// <see cref="WebRedirectUri"/> as a Redirect URI. Returns true when the grant was stored.
    /// </summary>
    public async Task<bool> ConnectLibraryAsync(string clientId, CancellationToken ct = default)
    {
        if (_disposed) return false;
        clientId = (clientId ?? "").Trim();
        if (!LooksLikeClientId(clientId))
        {
            LastError = "Paste the 32-letter Client ID from your Spotify app.";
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
            _userCanceled = false;
            _flowCts = linked;
        }

        TcpListener? listener = null;
        try
        {
            LastError = null;
            linked.Token.ThrowIfCancellationRequested();

            listener = StartLoopbackListener(out var port);
            var redirectUri = $"http://127.0.0.1:{port}{RedirectPath}";
            var (verifier, challenge, state) = CreatePkce();
            var url = BuildAuthorizeUrl(clientId, redirectUri, challenge, state);

            // Open the browser only after the loopback listener is ready, so the redirect cannot be missed.
            TryOpenUrl(url);
            Log.Info("Waiting for the Spotify library login in the browser.");

            var code = await WaitForAuthCodeAsync(listener, RedirectPath, state, linked.Token).ConfigureAwait(false);
            var payload = await ExchangeApiCodeAsync(clientId, redirectUri, code, verifier, linked.Token).ConfigureAwait(false);
            if (payload == null || string.IsNullOrWhiteSpace(payload.AccessToken))
            {
                LastError = "Spotify did not finish the library login. Try again.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(payload.RefreshToken))
            {
                LastError = "Spotify did not return a login token for your library. Try again.";
                return false;
            }

            StoredSession snapshot;
            lock (_tokenGate)
            {
                _apiClientId = clientId;
                _apiAccessToken = payload.AccessToken;
                _apiRefreshToken = payload.RefreshToken;
                _apiExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(payload.ExpiresIn > 0 ? payload.ExpiresIn : 3600);
                _apiScope = payload.Scope;
                snapshot = SnapshotLocked();
            }
            PersistSession(snapshot);

            LastError = null;
            Log.Info("Spotify library connected.");
            RaiseAuthStateChanged();
            return true;
        }
        catch (OperationCanceledException)
        {
            LastError = _userCanceled || ct.IsCancellationRequested
                ? "Spotify sign-in was canceled."
                : "Spotify sign-in timed out. Press Log in with browser to try again.";
            return false;
        }
        catch (SpotifyPairingException ex)
        {
            LastError = ex.Message;
            Log.Warn("Spotify library login failed: " + ex.Message);
            return false;
        }
        catch (HttpRequestException ex)
        {
            LastError = "Could not reach Spotify. Check your internet connection and try again.";
            Log.Warn("Spotify library login network error.", ex);
            return false;
        }
        catch (Exception ex)
        {
            LastError = "Spotify sign-in failed. Please try again.";
            Log.Error("Spotify library login failed.", ex);
            return false;
        }
        finally
        {
            try { listener?.Stop(); } catch (SocketException) { } catch (ObjectDisposedException) { }
            lock (_flowGate)
            {
                if (ReferenceEquals(_flowCts, linked)) _flowCts = null;
            }
            try { _connectGate.Release(); } catch (ObjectDisposedException) { /* Shutting down. */ }
        }
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string RandomToken(int bytes)
    {
        var buffer = new byte[bytes];
        RandomNumberGenerator.Fill(buffer);
        return Base64Url(buffer);
    }

    internal static (string Verifier, string Challenge, string State) CreatePkce()
    {
        var verifier = RandomToken(64);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge, RandomToken(24));
    }

    internal static string BuildAuthorizeUrl(string clientId, string redirectUri, string challenge, string state)
    {
        var scopes = Uri.EscapeDataString(string.Join(" ", ApiScopeList));
        return $"{AuthorizeEndpoint}?client_id={Uri.EscapeDataString(clientId)}&response_type=code" +
               $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&code_challenge_method=S256" +
               $"&code_challenge={Uri.EscapeDataString(challenge)}&state={Uri.EscapeDataString(state)}&scope={scopes}";
    }

    private static TcpListener StartLoopbackListener(out int port)
    {
        for (var p = WebRedirectPort; p < WebRedirectPort + 20; p++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, p);
                listener.Start();
                port = p;
                return listener;
            }
            catch (SocketException)
            {
                // Try the next loopback port. Spotify accepts any port on a registered loopback path in PKCE.
            }
        }
        throw new SpotifyPairingException($"Port {WebRedirectPort} is in use. Close the app that uses it and try again.");
    }

    internal static async Task<string> WaitForAuthCodeAsync(TcpListener listener, string redirectPath, string expectedState, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var stream = client.GetStream();

            var requestLine = await ReadRequestLineAsync(stream, ct).ConfigureAwait(false);
            var parts = requestLine.Split(' ');
            if (parts.Length < 2 || !parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                await WriteBrowserResponseAsync(stream, 400, "Bad request", "That request was not valid.", ct).ConfigureAwait(false);
                continue;
            }

            var target = parts[1];
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(target, UriKind.Absolute, out var absolute)) target = absolute.PathAndQuery;
            }
            var q = target.IndexOf('?');
            var path = q >= 0 ? target[..q] : target;
            var query = q >= 0 ? target[(q + 1)..] : "";

            // Browsers ask for /favicon.ico right away; answer it and keep waiting for the redirect.
            if (!string.Equals(path.TrimEnd('/'), redirectPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                await WriteBrowserResponseAsync(stream, 404, "Not found", "This is not the Goatify sign-in page.", ct).ConfigureAwait(false);
                continue;
            }

            var values = ParseQuery(query);
            values.TryGetValue("error", out var error);
            if (!string.IsNullOrEmpty(error))
            {
                await WriteBrowserResponseAsync(stream, 200, "Sign-in canceled", "Spotify sign-in was canceled. You can close this tab.", ct).ConfigureAwait(false);
                throw new SpotifyPairingException("Spotify sign-in was canceled in the browser.");
            }

            values.TryGetValue("state", out var state);
            values.TryGetValue("code", out var code);
            if (!string.Equals(state, expectedState, StringComparison.Ordinal))
            {
                await WriteBrowserResponseAsync(stream, 400, "Sign-in not valid", "Goatify could not verify this sign-in. Try again from Settings.", ct).ConfigureAwait(false);
                throw new SpotifyPairingException("Spotify sign-in response was not valid. Try again.");
            }
            if (string.IsNullOrWhiteSpace(code))
            {
                await WriteBrowserResponseAsync(stream, 400, "Sign-in not finished", "Spotify did not send a sign-in code. Try again from Settings.", ct).ConfigureAwait(false);
                throw new SpotifyPairingException("Spotify did not return a sign-in code. Try again.");
            }

            await WriteBrowserResponseAsync(stream, 200, "Goatify is connected", "Your Spotify library is connected. You can close this tab and return to Goatify.", ct).ConfigureAwait(false);
            return code;
        }
    }

    private static async Task<string> ReadRequestLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var total = 0;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (total < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeoutCts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
                var text = Encoding.ASCII.GetString(buffer, 0, total);
                var index = text.IndexOf('\n');
                if (index >= 0) return text[..index].Trim();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "";
        }
        return total > 0 ? Encoding.ASCII.GetString(buffer, 0, total).Split('\n')[0].Trim() : "";
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var value = eq >= 0 ? pair[(eq + 1)..] : "";
            try
            {
                key = Uri.UnescapeDataString(key.Replace('+', ' '));
                value = Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                continue;
            }
            if (key.Length > 0) result[key] = value;
        }
        return result;
    }

    private static async Task WriteBrowserResponseAsync(Stream stream, int status, string title, string message, CancellationToken ct)
    {
        var reason = status == 200 ? "OK" : status == 404 ? "Not Found" : "Bad Request";
        var html = "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
            "<title>Goatify</title><style>body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;" +
            "background:#11141b;color:#f3f5f9;font-family:'Segoe UI',system-ui,sans-serif}main{max-width:420px;padding:32px;text-align:center}" +
            "h1{margin:0 0 10px;font-size:22px;font-weight:600}p{margin:0;color:#a6adbd;font-size:14px;line-height:1.5}</style></head>" +
            $"<body><main><h1>{WebEscape(title)}</h1><p>{WebEscape(message)}</p></main></body></html>";
        var body = Encoding.UTF8.GetBytes(html);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    private static string WebEscape(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private async Task<TokenPayload?> ExchangeApiCodeAsync(string clientId, string redirectUri, string code, string verifier, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = verifier
            })
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return ParseTokenPayload(text);

        var (error, _) = ParseTokenError(text);
        Log.Warn($"Spotify library token exchange failed with HTTP {(int)response.StatusCode} ({error}).");
        throw new SpotifyPairingException(error switch
        {
            "invalid_client" => "Spotify does not know this Client ID. Copy the Client ID (not the Client Secret) from your Spotify app again.",
            "invalid_grant" or "access_denied" => "Spotify did not accept the login. Check that the app lists http://127.0.0.1:8989/login as a Redirect URI, then try again.",
            "invalid_scope" => "Spotify rejected the requested permissions for this app. Try again in a moment.",
            _ when (int)response.StatusCode == 429 => "Spotify is busy right now. Wait a moment and try again.",
            _ => "Spotify could not finish the library login. Try again."
        });
    }

    private bool PlaybackConnectedLocked()
        => !string.IsNullOrWhiteSpace(_refreshToken) &&
           string.Equals(_sessionClientId, DesktopClientId, StringComparison.Ordinal);

    private bool ApiConnectedLocked()
        => !string.IsNullOrWhiteSpace(_apiRefreshToken) && LooksLikeClientId(_apiClientId);

    private void ClearPlaybackLocked()
    {
        _sessionClientId = "";
        _accessToken = null;
        _refreshToken = null;
        _expiresAtUtc = DateTimeOffset.MinValue;
        _grantedScope = "";
    }

    private void ClearApiLocked()
    {
        _apiClientId = "";
        _apiAccessToken = null;
        _apiRefreshToken = null;
        _apiExpiresAtUtc = DateTimeOffset.MinValue;
        _apiScope = "";
    }

    /// <summary>
    /// Returns a valid token for the embedded player (desktop grant), refreshing it when needed.
    /// Returns null when the player is not linked or the refresh token is no longer valid.
    /// </summary>
    public async Task<string?> GetPlaybackAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_disposed) return null;

        DateTimeOffset observedExpiry;
        lock (_tokenGate)
        {
            if (!PlaybackConnectedLocked()) return null;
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
                if (!PlaybackConnectedLocked()) return null;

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

            var (outcome, payload) = await RequestRefreshAsync(DesktopClientId, refreshToken, ct).ConfigureAwait(false);
            if (outcome == RefreshOutcome.Rejected)
            {
                StoredSession snapshot;
                lock (_tokenGate)
                {
                    if (!string.Equals(_refreshToken, refreshToken, StringComparison.Ordinal)) return null;
                    ClearPlaybackLocked();
                    snapshot = SnapshotLocked();
                }
                PersistOrDelete(snapshot);
                LastError = "Your Spotify player link expired. Link the player again in Settings.";
                Log.Info("Spotify playback refresh token was no longer valid; player link removed.");
                RaiseAuthStateChanged();
                return null;
            }
            if (outcome != RefreshOutcome.Ok || payload == null) return null;

            StoredSession updated;
            lock (_tokenGate)
            {
                // The user disconnected or linked again while the refresh was in flight.
                if (!string.Equals(_refreshToken, refreshToken, StringComparison.Ordinal) || !PlaybackConnectedLocked())
                {
                    return null;
                }
                _sessionClientId = DesktopClientId;
                _accessToken = payload.AccessToken;
                _refreshToken = string.IsNullOrWhiteSpace(payload.RefreshToken) ? refreshToken : payload.RefreshToken;
                _expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(payload.ExpiresIn > 0 ? payload.ExpiresIn : 3600);
                if (!string.IsNullOrWhiteSpace(payload.Scope)) _grantedScope = payload.Scope;
                updated = SnapshotLocked();
            }
            PersistOrDelete(updated);
            return payload.AccessToken;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Returns a valid token for the Web API (library grant from the user's own Spotify app),
    /// refreshing it when needed. Returns null when the library login is missing or expired.
    /// </summary>
    public async Task<string?> GetApiAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_disposed) return null;

        DateTimeOffset observedExpiry;
        lock (_tokenGate)
        {
            if (!ApiConnectedLocked()) return null;
            observedExpiry = _apiExpiresAtUtc;
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_apiAccessToken) &&
                _apiExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(AccessTokenSafetyMarginSeconds))
            {
                return _apiAccessToken;
            }
        }

        await _apiRefreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string clientId;
            string refreshToken;
            lock (_tokenGate)
            {
                if (!ApiConnectedLocked()) return null;

                var refreshedByOther = _apiExpiresAtUtc > observedExpiry.AddSeconds(1);
                if (!string.IsNullOrWhiteSpace(_apiAccessToken) &&
                    _apiExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(AccessTokenSafetyMarginSeconds) &&
                    (!forceRefresh || refreshedByOther))
                {
                    return _apiAccessToken;
                }
                clientId = _apiClientId;
                refreshToken = _apiRefreshToken!;
            }

            var (outcome, payload) = await RequestRefreshAsync(clientId, refreshToken, ct).ConfigureAwait(false);
            if (outcome == RefreshOutcome.Rejected)
            {
                StoredSession snapshot;
                lock (_tokenGate)
                {
                    if (!string.Equals(_apiRefreshToken, refreshToken, StringComparison.Ordinal)) return null;
                    ClearApiLocked();
                    snapshot = SnapshotLocked();
                }
                PersistOrDelete(snapshot);
                LastError = "Your library login expired. Log in with the browser again in Settings.";
                Log.Info("Spotify library refresh token was no longer valid; library login removed.");
                RaiseAuthStateChanged();
                return null;
            }
            if (outcome != RefreshOutcome.Ok || payload == null) return null;

            StoredSession updated;
            lock (_tokenGate)
            {
                if (!string.Equals(_apiRefreshToken, refreshToken, StringComparison.Ordinal) || !ApiConnectedLocked())
                {
                    return null;
                }
                _apiAccessToken = payload.AccessToken;
                _apiRefreshToken = string.IsNullOrWhiteSpace(payload.RefreshToken) ? refreshToken : payload.RefreshToken;
                _apiExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(payload.ExpiresIn > 0 ? payload.ExpiresIn : 3600);
                if (!string.IsNullOrWhiteSpace(payload.Scope)) _apiScope = payload.Scope;
                updated = SnapshotLocked();
            }
            PersistOrDelete(updated);
            return payload.AccessToken;
        }
        finally
        {
            _apiRefreshGate.Release();
        }
    }

    // ---------------------------------------------------------------------
    // Device pairing endpoints
    // ---------------------------------------------------------------------

    private sealed record DeviceCodeGrant(string DeviceCode, string UserCode, string VerificationUrl, int ExpiresIn, int Interval);

    private sealed record PollResult(TokenPayload? Payload, bool Pending, bool SlowDown, string? Error);

    private async Task<DeviceCodeGrant> RequestDeviceCodeAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, DeviceAuthorizeEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = DesktopClientId,
                ["scope"] = string.Join(" ", ScopeList),
                ["intent"] = "login"
            })
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var (error, _) = ParseTokenError(text);
            Log.Warn($"Spotify pairing request failed with HTTP {(int)response.StatusCode} ({error}).");
            throw new SpotifyPairingException(error switch
            {
                "invalid_scope" => "Spotify rejected the requested permissions. Update Goatify and try again.",
                "unauthorized_client" or "invalid_client" => "Spotify rejected the sign-in request. Try again in a moment.",
                _ => "Spotify could not start sign-in right now. Try again in a moment."
            });
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var deviceCode = GetString(root, "device_code");
            var userCode = GetString(root, "user_code");
            var url = GetString(root, "verification_uri_complete");
            if (url.Length == 0) url = GetString(root, "verification_uri");
            if (url.Length == 0) url = PairingPage;
            var expiresIn = GetInt(root, "expires_in");
            var interval = GetInt(root, "interval");
            if (deviceCode.Length == 0 || userCode.Length == 0)
            {
                throw new SpotifyPairingException("Spotify returned an incomplete sign-in response. Try again.");
            }
            return new DeviceCodeGrant(deviceCode, userCode, url, expiresIn > 0 ? expiresIn : 600, interval > 0 ? interval : 5);
        }
        catch (JsonException ex)
        {
            throw new SpotifyPairingException("Spotify returned an unexpected sign-in response. Try again.", ex);
        }
    }

    private async Task<PollResult> PollTokenAsync(string deviceCode, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = DesktopClientId,
                ["grant_type"] = DeviceGrantType,
                ["device_code"] = deviceCode
            })
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            var payload = ParseTokenPayload(text);
            if (payload == null || string.IsNullOrWhiteSpace(payload.AccessToken))
                return new PollResult(null, false, false, "Spotify returned an incomplete sign-in response. Try again.");
            return new PollResult(payload, false, false, null);
        }

        var (error, _) = ParseTokenError(text);
        return error switch
        {
            "authorization_pending" => new PollResult(null, true, false, null),
            "slow_down" => new PollResult(null, false, true, null),
            "access_denied" => new PollResult(null, false, false, "Spotify sign-in was canceled in the browser."),
            "expired_token" => new PollResult(null, false, false, "The pairing code expired. Press Connect to get a new code."),
            _ => new PollResult(null, false, false, "Spotify sign-in did not complete. Try again.")
        };
    }

    private static void TryOpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // The pairing code stays visible in Settings, so the user can still open the page manually.
            Log.Warn("Could not open the browser for Spotify pairing.", ex);
        }
    }

    private sealed class SpotifyPairingException : Exception
    {
        public SpotifyPairingException(string message, Exception? inner = null) : base(message, inner) { }
    }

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

    private enum RefreshOutcome { Ok, Rejected, Failed }

    private async Task<(RefreshOutcome Outcome, TokenPayload? Payload)> RequestRefreshAsync(string clientId, string refreshToken, CancellationToken ct)
    {
        try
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
            if (response.IsSuccessStatusCode)
            {
                var payload = ParseTokenPayload(text);
                if (payload == null || string.IsNullOrWhiteSpace(payload.AccessToken))
                {
                    LastError = "Spotify returned an incomplete session refresh. Try again.";
                    return (RefreshOutcome.Failed, null);
                }
                return (RefreshOutcome.Ok, payload);
            }

            var (error, _) = ParseTokenError(text);
            if ((int)response.StatusCode is 400 or 401 &&
                string.Equals(error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
            {
                return (RefreshOutcome.Rejected, null);
            }

            LastError = (int)response.StatusCode == 429
                ? "Spotify is busy right now. Wait a moment and try again."
                : "Could not refresh the Spotify session. Check your connection.";
            Log.Warn($"Spotify token refresh failed with HTTP {(int)response.StatusCode}.");
            return (RefreshOutcome.Failed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            LastError = "Could not reach Spotify to refresh the session. Check your connection.";
            Log.Warn("Spotify token refresh failed.", ex);
            return (RefreshOutcome.Failed, null);
        }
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

        // Library grant from the user's own Spotify app (Web API).
        public string ApiClientId { get; set; } = "";
        public string ApiAccessToken { get; set; } = "";
        public string ApiRefreshToken { get; set; } = "";
        public DateTimeOffset ApiExpiresAtUtc { get; set; }
        public string ApiScope { get; set; } = "";
    }

    private StoredSession SnapshotLocked() => new()
    {
        ClientId = _sessionClientId,
        AccessToken = _accessToken ?? "",
        RefreshToken = _refreshToken ?? "",
        ExpiresAtUtc = _expiresAtUtc,
        Scope = _grantedScope,
        ApiClientId = _apiClientId,
        ApiAccessToken = _apiAccessToken ?? "",
        ApiRefreshToken = _apiRefreshToken ?? "",
        ApiExpiresAtUtc = _apiExpiresAtUtc,
        ApiScope = _apiScope
    };

    private void PersistOrDelete(StoredSession snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.RefreshToken) && string.IsNullOrWhiteSpace(snapshot.ApiRefreshToken))
            TryDeleteSessionFile();
        else
            PersistSession(snapshot);
    }

    private void PersistSession(StoredSession session)
    {
        lock (_persistLock)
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
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Stored Spotify session could not be read; starting signed out.");
            TryDeleteSessionFile();
            return;
        }

        if (session == null)
        {
            TryDeleteSessionFile();
            return;
        }

        if (!string.Equals(session.ClientId, DesktopClientId, StringComparison.Ordinal))
        {
            // Older sessions belong to a personal Client ID, which Spotify no longer accepts for playback.
            Log.Info("Discarding an older Spotify playback session; linking the player again is needed.");
            session.RefreshToken = "";
        }

        var playbackOk = !string.IsNullOrWhiteSpace(session.RefreshToken);
        var apiOk = LooksLikeClientId(session.ApiClientId) && !string.IsNullOrWhiteSpace(session.ApiRefreshToken);
        if (!playbackOk && !apiOk)
        {
            TryDeleteSessionFile();
            return;
        }

        lock (_tokenGate)
        {
            if (playbackOk)
            {
                _sessionClientId = session.ClientId;
                _accessToken = session.AccessToken;
                _refreshToken = session.RefreshToken;
                _expiresAtUtc = session.ExpiresAtUtc;
                _grantedScope = session.Scope ?? "";
            }
            if (apiOk)
            {
                _apiClientId = session.ApiClientId;
                _apiAccessToken = session.ApiAccessToken;
                _apiRefreshToken = session.ApiRefreshToken;
                _apiExpiresAtUtc = session.ApiExpiresAtUtc;
                _apiScope = session.ApiScope ?? "";
            }
        }
    }

    private void ClearSession()
    {
        lock (_tokenGate)
        {
            ClearPlaybackLocked();
            ClearApiLocked();
        }
        TryDeleteSessionFile();
    }

    private void TryDeleteSessionFile()
    {
        lock (_persistLock)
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

    private void RaisePairingStarted(SpotifyPairingInfo info)
    {
        try
        {
            PairingStarted?.Invoke(this, info);
        }
        catch (Exception ex)
        {
            Log.Warn("A Spotify pairing listener failed.", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelConnect();
        _http.Dispose();
    }
}
