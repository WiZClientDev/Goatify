using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Goatify.Infrastructure;

namespace Goatify.Services.Spotify;

/// <summary>Pairing code shown to the user while Spotify waits for approval.</summary>
public sealed record SpotifyPairingInfo(string Code, string VerificationUrl, DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Spotify sign-in for Goatify. Uses Spotify's OAuth device pairing flow
/// (enter a short code at spotify.com/pair) with the desktop client ID that
/// Spotify accepts for playback credentials. Tokens are stored per Windows
/// user with DPAPI and never written to settings or logs.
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
    private volatile SpotifyPairingInfo? _pairing;
    private volatile bool _userCanceled;

    public SpotifyAuthService(SettingsService settings, string dataDirectory)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("A data directory is required.", nameof(dataDirectory));

        Directory.CreateDirectory(dataDirectory);
        _sessionPath = Path.Combine(dataDirectory, "session.dat");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Goatify/2.1 (Windows desktop player)");
    }

    public string ClientId => DesktopClientId;

    public bool IsAuthenticated
    {
        get
        {
            lock (_tokenGate)
            {
                return !string.IsNullOrWhiteSpace(_refreshToken) &&
                       string.Equals(_sessionClientId, DesktopClientId, StringComparison.Ordinal);
            }
        }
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

    /// <summary>
    /// Returns a valid access token, refreshing it when needed. Returns null when signed out
    /// or when the refresh token is no longer valid.
    /// </summary>
    public async Task<string?> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_disposed) return null;

        DateTimeOffset observedExpiry;
        lock (_tokenGate)
        {
            if (!string.Equals(_sessionClientId, DesktopClientId, StringComparison.Ordinal) ||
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
                if (!string.Equals(_sessionClientId, DesktopClientId, StringComparison.Ordinal) ||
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

            var payload = await RefreshAccessTokenAsync(refreshToken, ct).ConfigureAwait(false);
            if (payload == null) return null;

            StoredSession snapshot;
            lock (_tokenGate)
            {
                // The user disconnected or paired a new session while the refresh was in flight.
                if (!string.Equals(_refreshToken, refreshToken, StringComparison.Ordinal) ||
                    !string.Equals(_sessionClientId, DesktopClientId, StringComparison.Ordinal))
                {
                    return null;
                }
                _sessionClientId = DesktopClientId;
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

    private async Task<TokenPayload?> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = DesktopClientId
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
                LastError = "Your Spotify session expired. Connect your account again in Settings.";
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
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or IOException or UnauthorizedAccessException)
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

        if (!string.Equals(session.ClientId, DesktopClientId, StringComparison.Ordinal))
        {
            // Older sessions belong to a personal Client ID, which Spotify no longer accepts for playback.
            Log.Info("Discarding an older Spotify session; pairing again is needed.");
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
