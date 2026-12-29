using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Goatify.Models;

namespace Goatify.Services.Spotify;

public sealed class SpotifyApiException : Exception
{
    public SpotifyApiException(string message, int statusCode = 0, string? apiMessage = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ApiMessage = apiMessage ?? "";
    }

    public int StatusCode { get; }
    public string ApiMessage { get; }
    public bool IsNoActiveDevice { get; init; }
    public bool IsPremiumRequired { get; init; }
    public bool IsRateLimited { get; init; }
    public bool IsQuotaExceeded { get; init; }
    public int RetryAfterSeconds { get; set; }
    public string FriendlyMessage { get; init; } = "";
}

/// <summary>
/// Thin client for the Spotify Web API. Handles bearer tokens, one automatic retry after
/// a 401 (forced token refresh) and after a 429 (Retry-After), and maps failures to
/// <see cref="SpotifyApiException"/> with user-friendly messages.
/// </summary>
public sealed class SpotifyApiClient
{
    private const string BaseUrl = "https://api.spotify.com/v1/";

    // Every Web API request (all pages, polling, commands) shares one spacing gate so the whole
    // app stays well inside Spotify's request budget for personal apps.
    private const int MinRequestSpacingMs = 350;

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly SpotifyAuthService _auth;
    private readonly SemaphoreSlim _paceGate = new(1, 1);
    private long _lastRequestTimestamp;

    public SpotifyApiClient(SpotifyAuthService auth, ArtworkService artwork, SettingsService settings)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _ = artwork;
        _ = settings;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Goatify/2.0 (Windows desktop client)");
        return client;
    }

    // ---------------------------------------------------------------------
    // Account, playback and devices
    // ---------------------------------------------------------------------

    public async Task<UserProfile?> GetProfileAsync(CancellationToken ct = default)
    {
        using var document = await SendAsync(HttpMethod.Get, "me", null, ct).ConfigureAwait(false);
        if (document == null) return null;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var id = GetString(root, "id");
        var displayName = GetString(root, "display_name");
        return new UserProfile
        {
            Id = id,
            DisplayName = displayName.Length > 0 ? displayName : (id.Length > 0 ? id : "Spotify listener"),
            ImageUrl = LargestImage(root),
            Product = GetString(root, "product"),
            Country = GetString(root, "country")
        };
    }

    public async Task<NowPlaying?> GetPlaybackAsync(CancellationToken ct = default)
    {
        using var document = await SendAsync(HttpMethod.Get, "me/player", null, ct).ConfigureAwait(false);
        if (document == null) return new NowPlaying(); // 204: no active playback or device.

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new NowPlaying();

        var item = GetObjectProperty(root, "item");
        if (item == null) return new NowPlaying();

        var track = ParseTrack(item.Value, allowLocal: true);
        if (track == null) return new NowPlaying();

        var progress = GetInt(root, "progress_ms");
        if (track.DurationMs > 0) progress = Math.Clamp(progress, 0, track.DurationMs);
        else progress = Math.Max(0, progress);

        var now = new NowPlaying
        {
            HasTrack = true,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            AlbumArtUrl = track.AlbumArtUrl,
            TrackId = track.IsEpisode ? "" : track.Id,
            TrackUri = track.Uri,
            IsEpisode = track.IsEpisode,
            DurationMs = track.DurationMs,
            ProgressMs = progress,
            IsPlaying = GetBool(root, "is_playing"),
            Shuffle = GetBool(root, "shuffle_state"),
            Repeat = ParseRepeat(GetString(root, "repeat_state"))
        };

        var context = GetObjectProperty(root, "context");
        if (context != null) now.ContextUri = GetString(context.Value, "uri");

        var device = GetObjectProperty(root, "device");
        if (device != null) now.VolumePercent = GetNullableInt(device.Value, "volume_percent");

        return now;
    }

    public async Task<List<DeviceInfo>> GetDevicesAsync(CancellationToken ct = default)
    {
        var result = new List<DeviceInfo>();
        using var document = await SendAsync(HttpMethod.Get, "me/player/devices", null, ct).ConfigureAwait(false);
        if (document == null) return result;

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("devices", out var devices) ||
            devices.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var device in devices.EnumerateArray())
        {
            if (device.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(device, "id");
            if (id.Length == 0) continue;
            result.Add(new DeviceInfo
            {
                Id = id,
                Name = GetString(device, "name"),
                Type = GetString(device, "type"),
                IsActive = GetBool(device, "is_active"),
                IsRestricted = GetBool(device, "is_restricted"),
                VolumePercent = GetNullableInt(device, "volume_percent")
            });
        }
        return result;
    }

    // ---------------------------------------------------------------------
    // Library and discovery
    // ---------------------------------------------------------------------

    public async Task<List<Track>> GetRecentlyPlayedAsync(int limit = 12, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        var result = new List<Track>();
        using var document = await SendAsync(
            HttpMethod.Get, $"me/player/recently-played?limit={limit}", null, ct).ConfigureAwait(false);
        if (document == null) return result;

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var trackElement = GetObjectProperty(item, "track");
            if (trackElement == null) continue;
            var track = ParseTrack(trackElement.Value);
            if (track != null) result.Add(track);
        }
        return result;
    }

    public async Task<List<Track>> GetTopTracksAsync(
        int limit = 10,
        string timeRange = "short_term",
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        var range = timeRange is "short_term" or "medium_term" or "long_term" ? timeRange : "short_term";
        var result = new List<Track>();
        using var document = await SendAsync(
            HttpMethod.Get, $"me/top/tracks?limit={limit}&time_range={range}", null, ct).ConfigureAwait(false);
        if (document == null) return result;

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in items.EnumerateArray())
        {
            var track = ParseTrack(item);
            if (track != null) result.Add(track);
        }
        return result;
    }

    public async Task<List<PlaylistSummary>> GetPlaylistsAsync(int limit = 30, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        var result = new List<PlaylistSummary>();
        using var document = await SendAsync(
            HttpMethod.Get, $"me/playlists?limit={limit}", null, ct).ConfigureAwait(false);
        if (document == null) return result;

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in items.EnumerateArray())
        {
            var playlist = ParsePlaylist(item);
            if (playlist != null) result.Add(playlist);
        }
        return result;
    }

    /// <summary>One page of a playlist's items (50 per page, Spotify's current maximum).</summary>
    public async Task<PagedResult<Track>> GetPlaylistTracksPageAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId)) return new PagedResult<Track>();
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 50);
        var id = Uri.EscapeDataString(playlistId.Trim());
        using var document = await SendAsync(
            HttpMethod.Get, $"playlists/{id}/items?limit={limit}&offset={offset}", null, ct).ConfigureAwait(false);
        return ParseTrackPage(document, offset);
    }

    /// <summary>Loads every page of a playlist's items.</summary>
    public async Task<List<Track>> GetPlaylistTracksAsync(string playlistId, CancellationToken ct = default)
    {
        var all = new List<Track>();
        var offset = 0;
        for (var guard = 0; guard < 2000; guard++)
        {
            var page = await GetPlaylistTracksPageAsync(playlistId, offset, 50, ct).ConfigureAwait(false);
            all.AddRange(page.Items);
            if (!page.HasMore || page.NextOffset <= offset || page.Items.Count == 0) break;
            offset = page.NextOffset;
        }
        return all;
    }

    /// <summary>One page of Liked Songs (50 per page), including total count and the next offset.</summary>
    public async Task<PagedResult<Track>> GetSavedTracksPageAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        offset = Math.Max(0, offset);
        using var document = await SendAsync(
            HttpMethod.Get, $"me/tracks?limit={limit}&offset={offset}", null, ct).ConfigureAwait(false);
        return ParseTrackPage(document, offset);
    }

    /// <summary>Loads the first page of Liked Songs.</summary>
    public async Task<List<Track>> GetSavedTracksAsync(int limit = 50, CancellationToken ct = default)
    {
        var page = await GetSavedTracksPageAsync(0, limit, ct).ConfigureAwait(false);
        return page.Items;
    }

    /// <summary>One page of the user's playlists (50 per page).</summary>
    public async Task<PagedResult<PlaylistSummary>> GetPlaylistsPageAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        offset = Math.Max(0, offset);
        var items = new List<PlaylistSummary>();
        using var document = await SendAsync(
            HttpMethod.Get, $"me/playlists?limit={limit}&offset={offset}", null, ct).ConfigureAwait(false);
        if (document == null) return new PagedResult<PlaylistSummary>();

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("items", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return new PagedResult<PlaylistSummary>();
        }

        var rawCount = 0;
        foreach (var item in array.EnumerateArray())
        {
            rawCount++;
            var playlist = ParsePlaylist(item);
            if (playlist != null) items.Add(playlist);
        }

        var total = GetInt(root, "total");
        var next = GetString(root, "next");
        return new PagedResult<PlaylistSummary>
        {
            Items = items,
            Total = total,
            NextOffset = offset + rawCount,
            HasMore = rawCount > 0 && (next.Length > 0 || (total > 0 && offset + rawCount < total))
        };
    }

    private static PagedResult<Track> ParseTrackPage(JsonDocument? document, int offset)
    {
        if (document == null) return new PagedResult<Track>();
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return new PagedResult<Track>();
        }

        var list = new List<Track>();
        var rawCount = 0;
        foreach (var entry in items.EnumerateArray())
        {
            rawCount++;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var item = GetObjectProperty(entry, "track") ?? GetObjectProperty(entry, "item");
            if (item == null) continue;
            var track = ParseTrack(item.Value);
            if (track != null) list.Add(track);
        }

        var total = GetInt(root, "total");
        var next = GetString(root, "next");
        return new PagedResult<Track>
        {
            Items = list,
            Total = total,
            NextOffset = offset + rawCount,
            HasMore = rawCount > 0 && (next.Length > 0 || (total > 0 && offset + rawCount < total))
        };
    }

    public async Task<bool> IsTrackSavedAsync(string trackId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return false;
        // Spotify's February 2026 API uses one library endpoint with Spotify URIs.
        var uri = Uri.EscapeDataString($"spotify:track:{trackId.Trim()}");
        using var document = await SendAsync(
            HttpMethod.Get, $"me/library/contains?uris={uri}", null, ct).ConfigureAwait(false);
        if (document == null) return false;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in root.EnumerateArray())
        {
            return item.ValueKind == JsonValueKind.True;
        }
        return false;
    }

    public async Task<bool> SetTrackSavedAsync(string trackId, bool saved, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return false;
        var uri = Uri.EscapeDataString($"spotify:track:{trackId.Trim()}");
        var url = $"me/library?uris={uri}";
        using var document = await SendAsync(saved ? HttpMethod.Put : HttpMethod.Delete, url, null, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<SearchResults> SearchAsync(string query, CancellationToken ct = default)
    {
        var results = new SearchResults();
        if (string.IsNullOrWhiteSpace(query)) return results;
        var q = Uri.EscapeDataString(query.Trim());
        using var document = await SendAsync(
            HttpMethod.Get,
            $"search?q={q}&type=track,album,artist,playlist&limit=8",
            null, ct).ConfigureAwait(false);
        if (document == null) return results;

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return results;

        var tracks = GetObjectProperty(root, "tracks");
        if (tracks != null && TryGetArray(tracks.Value, "items", out var trackItems))
        {
            foreach (var item in trackItems.EnumerateArray())
            {
                var track = ParseTrack(item);
                if (track == null) continue;
                results.Tracks.Add(track);
                if (results.Tracks.Count >= 8) break;
            }
        }

        var playlists = GetObjectProperty(root, "playlists");
        if (playlists != null && TryGetArray(playlists.Value, "items", out var playlistItems))
        {
            foreach (var item in playlistItems.EnumerateArray())
            {
                var playlist = ParsePlaylist(item);
                if (playlist == null) continue;
                results.Playlists.Add(playlist);
                if (results.Playlists.Count >= 6) break;
            }
        }

        var albums = GetObjectProperty(root, "albums");
        if (albums != null && TryGetArray(albums.Value, "items", out var albumItems))
        {
            foreach (var item in albumItems.EnumerateArray())
            {
                var album = ParseAlbum(item);
                if (album == null) continue;
                results.Albums.Add(album);
                if (results.Albums.Count >= 6) break;
            }
        }

        var artists = GetObjectProperty(root, "artists");
        if (artists != null && TryGetArray(artists.Value, "items", out var artistItems))
        {
            foreach (var item in artistItems.EnumerateArray())
            {
                var artist = ParseArtist(item);
                if (artist == null) continue;
                results.Artists.Add(artist);
                if (results.Artists.Count >= 6) break;
            }
        }

        return results;
    }

    // ---------------------------------------------------------------------
    // Player commands
    // ---------------------------------------------------------------------

    public async Task PlayAsync(
        string? contextUri = null,
        IReadOnlyList<string>? uris = null,
        int? offset = null,
        string? deviceId = null,
        CancellationToken ct = default)
    {
        var url = WithDevice("me/player/play", deviceId);
        var body = BuildPlayBody(contextUri, uris, offset);
        using var document = await SendAsync(HttpMethod.Put, url, body, ct).ConfigureAwait(false);
    }

    public async Task PauseAsync(string? deviceId = null, CancellationToken ct = default)
    {
        using var document = await SendAsync(
            HttpMethod.Put, WithDevice("me/player/pause", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task NextAsync(string? deviceId = null, CancellationToken ct = default)
    {
        using var document = await SendAsync(
            HttpMethod.Post, WithDevice("me/player/next", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task PreviousAsync(string? deviceId = null, CancellationToken ct = default)
    {
        using var document = await SendAsync(
            HttpMethod.Post, WithDevice("me/player/previous", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task SeekAsync(int positionMs, string? deviceId = null, CancellationToken ct = default)
    {
        var position = Math.Max(0, positionMs);
        using var document = await SendAsync(
            HttpMethod.Put, WithDevice($"me/player/seek?position_ms={position}", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task SetVolumeAsync(int volumePercent, string? deviceId = null, CancellationToken ct = default)
    {
        var volume = Math.Clamp(volumePercent, 0, 100);
        using var document = await SendAsync(
            HttpMethod.Put, WithDevice($"me/player/volume?volume_percent={volume}", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task SetShuffleAsync(bool shuffle, string? deviceId = null, CancellationToken ct = default)
    {
        var state = shuffle ? "true" : "false";
        using var document = await SendAsync(
            HttpMethod.Put, WithDevice($"me/player/shuffle?state={state}", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task SetRepeatAsync(RepeatMode mode, string? deviceId = null, CancellationToken ct = default)
    {
        var state = mode switch
        {
            RepeatMode.Track => "track",
            RepeatMode.Context => "context",
            _ => "off"
        };
        using var document = await SendAsync(
            HttpMethod.Put, WithDevice($"me/player/repeat?state={state}", deviceId), null, ct).ConfigureAwait(false);
    }

    public async Task TransferPlaybackAsync(string deviceId, bool play = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        var body = BuildTransferBody(deviceId.Trim(), play);
        using var document = await SendAsync(HttpMethod.Put, "me/player", body, ct).ConfigureAwait(false);
    }

    public async Task AddToQueueAsync(string uri, string? deviceId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uri)) return;
        var url = WithDevice($"me/player/queue?uri={Uri.EscapeDataString(uri.Trim())}", deviceId);
        using var document = await SendAsync(HttpMethod.Post, url, null, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------
    // HTTP core
    // ---------------------------------------------------------------------

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken ct)
    {
        var authRetried = false;
        var rateRetried = false;
        var forceRefresh = false;

        while (true)
        {
            string? token;
            try
            {
                token = await _auth.GetApiAccessTokenAsync(forceRefresh, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
            {
                throw MakeNetworkException(ex);
            }
            forceRefresh = false;

            if (string.IsNullOrWhiteSpace(token))
            {
                if (authRetried) throw SessionExpired();
                if (_auth.IsAuthenticated && !_auth.HasApiAccess) throw LibraryLoginNeeded();
                throw NotSignedIn();
            }

            using var request = new HttpRequestMessage(method, BuildUrl(url));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (jsonBody != null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            await PaceAsync(ct).ConfigureAwait(false);

            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                throw MakeNetworkException(ex);
            }
            catch (TaskCanceledException ex)
            {
                throw new SpotifyApiException("Spotify request timed out.", 0, inner: ex)
                {
                    FriendlyMessage = "Spotify took too long to respond. Try again."
                };
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;

                if (response.StatusCode == HttpStatusCode.Unauthorized && !authRetried)
                {
                    authRetried = true;
                    forceRefresh = true;
                    continue;
                }

                if (statusCode == 429)
                {
                    var body429 = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var limited = CreateApiException(response.StatusCode, body429);
                    var delay = GetRetryDelay(response);
                    limited.RetryAfterSeconds = (int)Math.Ceiling(delay.TotalSeconds);
                    // A quota error is not a short rate limit: do not retry automatically.
                    if (!limited.IsQuotaExceeded && !rateRetried)
                    {
                        rateRetried = true;
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        continue;
                    }
                    throw limited;
                }

                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    if (string.IsNullOrWhiteSpace(text)) return null;
                    // Player commands (pause, seek, next, play, ...) can answer 200 with a short
                    // plain-text receipt and no Content-Type instead of 204 with an empty body.
                    // Treat that as "done, no data". Bodies from JSON endpoints still have to
                    // be JSON, so a proxy or error page cannot silently look like empty data.
                    var first = text.AsSpan().TrimStart("\uFEFF \t\r\n");
                    if (first.Length == 0) return null;
                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if (first[0] != '{' && first[0] != '[' && string.IsNullOrEmpty(mediaType))
                    {
                        return null;
                    }
                    try
                    {
                        return JsonDocument.Parse(text);
                    }
                    catch (JsonException ex)
                    {
                        throw new SpotifyApiException("Spotify returned an unexpected response.", statusCode, inner: ex)
                        {
                            FriendlyMessage = "Spotify returned an unexpected response. Try again."
                        };
                    }
                }

                throw CreateApiException(response.StatusCode, text);
            }
        }
    }

    private async Task PaceAsync(CancellationToken ct)
    {
        await _paceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_lastRequestTimestamp != 0)
            {
                var elapsedMs = (Stopwatch.GetTimestamp() - _lastRequestTimestamp) * 1000.0 / Stopwatch.Frequency;
                var waitMs = MinRequestSpacingMs - elapsedMs;
                if (waitMs > 0) await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
            }
            _lastRequestTimestamp = Stopwatch.GetTimestamp();
        }
        finally
        {
            _paceGate.Release();
        }
    }

    private static string BuildUrl(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }
        return BaseUrl + url.TrimStart('/');
    }

    private static string WithDevice(string url, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return url;
        var separator = url.Contains('?') ? "&" : "?";
        return $"{url}{separator}device_id={Uri.EscapeDataString(deviceId.Trim())}";
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response)
    {
        TimeSpan delay;
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            delay = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            delay = date - DateTimeOffset.UtcNow;
        }
        else
        {
            delay = TimeSpan.FromSeconds(1);
        }

        if (delay < TimeSpan.FromMilliseconds(500)) delay = TimeSpan.FromMilliseconds(500);
        if (delay > TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
        return delay;
    }

    private static SpotifyApiException NotSignedIn()
        => new("No Spotify access token is available.", 401)
        {
            FriendlyMessage = "Connect your Spotify account in Settings to use this feature."
        };

    private static SpotifyApiException SessionExpired()
        => new("The Spotify session expired.", 401)
        {
            FriendlyMessage = "Your Spotify session expired. Reconnect your account in Settings."
        };

    private static SpotifyApiException LibraryLoginNeeded()
        => new("No Spotify library token is available.", 401)
        {
            FriendlyMessage = "Finish the Spotify library login in Settings: paste your Spotify app Client ID and log in with the browser."
        };

    private static SpotifyApiException MakeNetworkException(Exception inner)
        => new("Could not reach Spotify.", 0, inner: inner)
        {
            FriendlyMessage = "Could not reach Spotify. Check your internet connection and try again."
        };

    private static SpotifyApiException CreateApiException(HttpStatusCode statusCode, string body)
    {
        var numericStatus = (int)statusCode;
        var message = "";
        var reason = "";
        var oauthError = "";
        var oauthDescription = "";

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    message = GetString(error, "message");
                    reason = GetString(error, "reason");
                }
                else if (error.ValueKind == JsonValueKind.String)
                {
                    oauthError = error.GetString() ?? "";
                    oauthDescription = GetString(root, "error_description");
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body; use the status code only.
        }

        var lowerMessage = message.ToLowerInvariant();
        var upperReason = reason.ToUpperInvariant();
        var noActiveDevice = upperReason == "NO_ACTIVE_DEVICE" ||
                             lowerMessage.Contains("no active device") ||
                             lowerMessage.Contains("device not found");
        var premiumRequired = upperReason == "PREMIUM_REQUIRED" ||
                              lowerMessage.Contains("premium required") ||
                              lowerMessage.Contains("restriction violated");

        string friendly;
        if (noActiveDevice)
        {
            friendly = "Goatify's player is not connected to Spotify right now. Wait a moment and try again.";
        }
        else if (premiumRequired)
        {
            friendly = "In-app playback needs an active Spotify Premium account, or this track is restricted.";
        }
        else if (numericStatus == 401)
        {
            friendly = "Your Spotify session expired. Reconnect your account in Settings.";
        }
        else if (numericStatus == 429)
        {
            friendly = upperReason == "QUOTA_EXCEEDED"
                ? "Spotify's request limit for your Spotify app is reached for now. Wait a bit, then try again."
                : "Spotify is rate-limiting requests. Try again in a moment.";
        }
        else if (numericStatus == 403)
        {
            friendly = "Spotify did not allow that action for this account or item.";
        }
        else if (numericStatus == 404)
        {
            friendly = "Spotify could not find that item.";
        }
        else if (numericStatus >= 500)
        {
            friendly = "Spotify is having trouble right now. Try again in a moment.";
        }
        else if (numericStatus == 400)
        {
            friendly = "Spotify could not complete that request.";
        }
        else
        {
            friendly = "Spotify could not complete that request. Try again.";
        }

        var apiMessage = !string.IsNullOrWhiteSpace(message)
            ? message
            : (oauthError + (string.IsNullOrWhiteSpace(oauthDescription) ? "" : ": " + oauthDescription)).Trim();

        return new SpotifyApiException($"Spotify API error {numericStatus}: {apiMessage}", numericStatus, apiMessage)
        {
            IsNoActiveDevice = noActiveDevice,
            IsPremiumRequired = premiumRequired,
            IsRateLimited = numericStatus == 429,
            IsQuotaExceeded = upperReason == "QUOTA_EXCEEDED",
            FriendlyMessage = friendly
        };
    }

    private static string BuildPlayBody(string? contextUri, IReadOnlyList<string>? uris, int? offset)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(contextUri))
            {
                writer.WriteString("context_uri", contextUri.Trim());
            }
            else if (uris != null)
            {
                var playable = uris
                    .Where(uri => !string.IsNullOrWhiteSpace(uri))
                    .Select(uri => uri.Trim())
                    .Take(100)
                    .ToList();
                if (playable.Count > 0)
                {
                    writer.WritePropertyName("uris");
                    writer.WriteStartArray();
                    foreach (var uri in playable) writer.WriteStringValue(uri);
                    writer.WriteEndArray();
                }
            }
            if (offset.HasValue && offset.Value >= 0)
            {
                writer.WritePropertyName("offset");
                writer.WriteStartObject();
                writer.WriteNumber("position", offset.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildTransferBody(string deviceId, bool play)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("device_ids");
            writer.WriteStartArray();
            writer.WriteStringValue(deviceId);
            writer.WriteEndArray();
            writer.WriteBoolean("play", play);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // ---------------------------------------------------------------------
    // JSON parsing
    // ---------------------------------------------------------------------

    private static Track? ParseTrack(JsonElement track, bool allowLocal = false)
    {
        if (track.ValueKind != JsonValueKind.Object) return null;

        var uri = GetString(track, "uri");
        if (string.IsNullOrWhiteSpace(uri)) return null;
        if (!allowLocal && GetBool(track, "is_local")) return null;

        var type = GetString(track, "type");
        var isEpisode = string.Equals(type, "episode", StringComparison.OrdinalIgnoreCase) ||
                        (type.Length == 0 && GetObjectProperty(track, "show") != null);
        var title = GetString(track, "name");
        var duration = Math.Max(0, GetInt(track, "duration_ms"));

        if (isEpisode)
        {
            var show = GetObjectProperty(track, "show");
            var publisher = show != null ? GetString(show.Value, "publisher") : "";
            var showName = show != null ? GetString(show.Value, "name") : "";
            if (publisher.Length == 0) publisher = showName;
            var art = show != null ? LargestImage(show.Value) : "";
            if (art.Length == 0) art = LargestImage(track);

            return new Track
            {
                Id = "",
                Uri = uri,
                Title = title.Length > 0 ? title : "Untitled episode",
                Artist = publisher.Length > 0 ? publisher : "Podcast",
                Album = showName,
                AlbumArtUrl = art,
                DurationMs = duration,
                IsEpisode = true
            };
        }

        var album = GetObjectProperty(track, "album");
        var artists = JoinArtists(track);
        var albumArt = album != null ? LargestImage(album.Value) : "";
        if (albumArt.Length == 0) albumArt = LargestImage(track);

        return new Track
        {
            Id = GetString(track, "id"),
            Uri = uri,
            Title = title.Length > 0 ? title : "Untitled track",
            Artist = artists.Length > 0 ? artists : "Unknown artist",
            Album = album != null ? GetString(album.Value, "name") : "",
            AlbumArtUrl = albumArt,
            DurationMs = duration,
            IsEpisode = false
        };
    }

    private static PlaylistSummary? ParsePlaylist(JsonElement playlist)
    {
        if (playlist.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(playlist, "id");
        var uri = GetString(playlist, "uri");
        if (id.Length == 0 && uri.Length == 0) return null;

        var name = GetString(playlist, "name");
        if (name.Length == 0) name = "Untitled playlist";

        var trackCount = 0;
        var tracks = GetObjectProperty(playlist, "tracks");
        if (tracks != null) trackCount = GetInt(tracks.Value, "total");
        if (trackCount == 0)
        {
            var items = GetObjectProperty(playlist, "items");
            if (items != null) trackCount = GetInt(items.Value, "total");
        }

        var ownerName = "";
        var owner = GetObjectProperty(playlist, "owner");
        if (owner != null) ownerName = GetString(owner.Value, "display_name");

        return new PlaylistSummary
        {
            Id = id,
            Uri = uri.Length > 0 ? uri : $"spotify:playlist:{id}",
            Name = name,
            Description = GetString(playlist, "description"),
            ImageUrl = LargestImage(playlist),
            OwnerName = ownerName,
            TrackCount = Math.Max(0, trackCount)
        };
    }

    private static AlbumSummary? ParseAlbum(JsonElement album)
    {
        if (album.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(album, "id");
        var uri = GetString(album, "uri");
        if (id.Length == 0 && uri.Length == 0) return null;

        var name = GetString(album, "name");
        if (name.Length == 0) return null;

        var releaseDate = GetString(album, "release_date");
        var year = releaseDate.Length >= 4 ? releaseDate[..4] : releaseDate;
        var artists = JoinArtists(album);
        return new AlbumSummary
        {
            Id = id,
            Uri = uri.Length > 0 ? uri : $"spotify:album:{id}",
            Name = name,
            Artist = artists.Length > 0 ? artists : "Unknown artist",
            ImageUrl = LargestImage(album),
            ReleaseYear = year
        };
    }

    private static ArtistSummary? ParseArtist(JsonElement artist)
    {
        if (artist.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(artist, "id");
        var uri = GetString(artist, "uri");
        var name = GetString(artist, "name");
        if (name.Length == 0) return null;
        if (id.Length == 0 && uri.Length == 0) return null;

        return new ArtistSummary
        {
            Id = id,
            Uri = uri.Length > 0 ? uri : $"spotify:artist:{id}",
            Name = name,
            ImageUrl = LargestImage(artist)
        };
    }

    private static RepeatMode ParseRepeat(string repeatState) => repeatState.ToLowerInvariant() switch
    {
        "track" => RepeatMode.Track,
        "context" => RepeatMode.Context,
        _ => RepeatMode.Off
    };

    private static string JoinArtists(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty("artists", out var artists) ||
            artists.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var names = new List<string>();
        foreach (var artist in artists.EnumerateArray())
        {
            if (artist.ValueKind != JsonValueKind.Object) continue;
            var name = GetString(artist, "name");
            if (name.Length > 0) names.Add(name);
        }
        return string.Join(", ", names);
    }

    private static string LargestImage(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty("images", out var images) ||
            images.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var bestUrl = "";
        var bestScore = -1;
        foreach (var image in images.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object) continue;
            var url = GetString(image, "url");
            if (url.Length == 0) continue;
            var width = Math.Max(0, GetInt(image, "width"));
            var height = Math.Max(0, GetInt(image, "height"));
            var score = width > 0 || height > 0 ? width * 10000 + height : 0;
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = url;
            }
        }
        return bestUrl;
    }

    private static bool TryGetArray(JsonElement obj, string property, out JsonElement array)
    {
        array = default;
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Array)
        {
            array = value;
            return true;
        }
        return false;
    }

    private static JsonElement? GetObjectProperty(JsonElement obj, string property)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return value;
        }
        return null;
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

    private static bool GetBool(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var value))
            return false;
        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.False) return false;
        if (value.ValueKind == JsonValueKind.String &&
            bool.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }
        return false;
    }

    private static int GetInt(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out var number)) return number;
            if (value.TryGetDouble(out var real) && real is > int.MinValue and < int.MaxValue) return (int)real;
        }
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return 0;
    }

    private static int? GetNullableInt(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out var number)) return number;
            if (value.TryGetDouble(out var real) && real is > int.MinValue and < int.MaxValue) return (int)real;
        }
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }
}
