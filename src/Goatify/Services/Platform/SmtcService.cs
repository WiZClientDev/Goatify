using System.Windows.Media;
using Goatify.Infrastructure;
using Goatify.Models;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Goatify.Services.Platform;

/// <summary>
/// Controls the Spotify desktop app through Windows System Media Transport Controls.
/// This path needs no Spotify account, so the player bar and widgets work out of the box.
/// </summary>
public sealed class SmtcService : IDesktopMediaService
{
    private const string NoSessionMessage = "No active Spotify desktop session. Open Spotify and start a song.";

    private readonly ArtworkService _artwork;
    private readonly SemaphoreSlim _updateGate = new(1, 1);

    private volatile DesktopMediaState _state = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private string _trackKey = "";
    private ImageSource? _currentArt;
    private long _artVersion;
    private DateTime _lastArtAttemptUtc = DateTime.MinValue;

    private int _refreshRunning;
    private int _refreshAgain;
    private volatile bool _disposed;

    public SmtcService(ArtworkService artwork)
    {
        _artwork = artwork;
    }

    public bool IsAvailable => _manager != null && !_disposed;
    public DesktopMediaState State => _state;
    public event EventHandler? StateChanged;

    public async Task InitializeAsync()
    {
        if (_disposed) return;
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (manager == null || _disposed) return;

            _manager = manager;
            manager.CurrentSessionChanged += OnCurrentSessionChanged;
            await RefreshOnceAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Windows media session manager is unavailable; desktop controls are disabled.", ex);
            _manager = null;
            Publish(new DesktopMediaState());
        }
    }

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        TimelinePropertiesChangedEventArgs args)
    {
        ScheduleRefresh();
    }

    /// <summary>Coalesces bursts of SMTC events into serialized refresh passes.</summary>
    private void ScheduleRefresh()
    {
        if (_disposed || _manager == null) return;
        Interlocked.Exchange(ref _refreshAgain, 1);
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!_disposed)
                {
                    Interlocked.Exchange(ref _refreshAgain, 0);
                    await RefreshOnceAsync();
                    if (Volatile.Read(ref _refreshAgain) == 0) break;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("SMTC refresh failed", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
                if (!_disposed && Volatile.Read(ref _refreshAgain) == 1) ScheduleRefresh();
            }
        });
    }

    private async Task RefreshOnceAsync()
    {
        await _updateGate.WaitAsync();
        try
        {
            if (_disposed || _manager == null) return;

            GlobalSystemMediaTransportControlsSession? chosen = null;
            try
            {
                chosen = ChooseSpotifySession(_manager);
            }
            catch (Exception ex)
            {
                Log.Warn("Could not enumerate media sessions", ex);
            }

            if (!ReferenceEquals(chosen, _session))
            {
                DetachSession(_session);
                _session = chosen;
                AttachSession(_session);
                _trackKey = "";
                _currentArt = null;
                _artVersion++;
                _lastArtAttemptUtc = DateTime.MinValue;
            }

            var session = _session;
            if (session == null)
            {
                Publish(new DesktopMediaState());
                return;
            }

            GlobalSystemMediaTransportControlsSessionPlaybackInfo? playback;
            GlobalSystemMediaTransportControlsSessionTimelineProperties timeline;
            try
            {
                playback = session.GetPlaybackInfo();
                timeline = session.GetTimelineProperties();
            }
            catch (Exception ex)
            {
                Log.Warn("Spotify media session could not be read", ex);
                Publish(new DesktopMediaState());
                return;
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties? media = null;
            try
            {
                media = await session.TryGetMediaPropertiesAsync();
            }
            catch (Exception ex)
            {
                Log.Warn("Could not read media properties", ex);
            }

            var title = (media?.Title ?? "").Trim();
            if (media == null || string.IsNullOrEmpty(title))
            {
                // Metadata is not ready yet or the session has nothing loaded.
                Publish(new DesktopMediaState { SourceAppId = SafeSourceAppId(session) });
                return;
            }

            var artist = FirstNonEmpty(media.Artist, media.AlbumArtist, media.Subtitle, "Spotify");
            var album = (media.AlbumTitle ?? "").Trim();
            var key = $"{title}\u001f{artist}\u001f{album}";
            if (!string.Equals(key, _trackKey, StringComparison.Ordinal))
            {
                _trackKey = key;
                _currentArt = null;
                _artVersion++;
                _lastArtAttemptUtc = DateTime.MinValue;
            }

            var art = _currentArt;
            if (art == null && media.Thumbnail != null &&
                (DateTime.UtcNow - _lastArtAttemptUtc).TotalMilliseconds > 1800)
            {
                _lastArtAttemptUtc = DateTime.UtcNow;
                var version = _artVersion;
                var bytes = await ReadThumbnailBytesAsync(media.Thumbnail);
                if (bytes != null && version == _artVersion && !_disposed)
                {
                    var decoded = _artwork.FromBytes(bytes, 512);
                    if (decoded != null && version == _artVersion)
                    {
                        _currentArt = decoded;
                        art = decoded;
                    }
                }
            }

            var durationMs = (timeline.EndTime - timeline.StartTime).TotalMilliseconds;
            if (durationMs <= 0) durationMs = timeline.EndTime.TotalMilliseconds;
            if (double.IsNaN(durationMs) || double.IsInfinity(durationMs) || durationMs < 0) durationMs = 0;
            if (durationMs > int.MaxValue) durationMs = int.MaxValue;

            var positionMs = (timeline.Position - timeline.StartTime).TotalMilliseconds;
            if (double.IsNaN(positionMs) || double.IsInfinity(positionMs) || positionMs < 0) positionMs = 0;
            if (durationMs > 0) positionMs = Math.Min(positionMs, durationMs);
            if (positionMs > int.MaxValue) positionMs = int.MaxValue;

            var isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var controls = playback?.Controls;

            var newState = new DesktopMediaState
            {
                HasSession = true,
                Title = title,
                Artist = artist,
                Album = album,
                SourceAppId = SafeSourceAppId(session),
                DurationMs = (int)durationMs,
                PositionMs = (int)positionMs,
                IsPlaying = isPlaying,
                CanNext = controls?.IsNextEnabled ?? true,
                CanPrevious = controls?.IsPreviousEnabled ?? true,
                CanSeek = durationMs > 0,
                Shuffle = playback?.IsShuffleActive ?? false,
                Repeat = MapRepeat(playback?.AutoRepeatMode),
                AlbumArt = art
            };

            Publish(newState);
        }
        finally
        {
            _updateGate.Release();
        }
    }

    private static GlobalSystemMediaTransportControlsSession? ChooseSpotifySession(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var all = new List<GlobalSystemMediaTransportControlsSession>();
        try
        {
            foreach (var item in manager.GetSessions())
            {
                if (item != null) all.Add(item);
            }
        }
        catch
        {
            // Fall through to the current session check.
        }

        try
        {
            var current = manager.GetCurrentSession();
            if (current != null && !all.Any(s => string.Equals(s.SourceAppUserModelId, current.SourceAppUserModelId, StringComparison.Ordinal)))
                all.Add(current);
        }
        catch
        {
            // No current session.
        }

        var spotifySessions = all
            .Where(s => SafeSourceAppId(s).Contains("spotify", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (spotifySessions.Count == 0) return null;

        foreach (var s in spotifySessions)
        {
            try
            {
                if (s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    return s;
            }
            catch
            {
                // Ignore sessions that disappear while enumerating.
            }
        }

        return spotifySessions[0];
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session == null) return;
        try
        {
            session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            session.PlaybackInfoChanged += OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not attach to Spotify media session", ex);
        }
    }

    private void DetachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session == null) return;
        try { session.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
        try { session.PlaybackInfoChanged -= OnPlaybackInfoChanged; } catch { }
        try { session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged; } catch { }
    }

    private static async Task<byte[]?> ReadThumbnailBytesAsync(IRandomAccessStreamReference reference)
    {
        try
        {
            using var stream = await reference.OpenReadAsync();
            if (stream == null || stream.Size == 0 || stream.Size > 12_000_000) return null;

            var size = (uint)stream.Size;
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            var loaded = await reader.LoadAsync(size);
            if (loaded == 0) return null;

            var bytes = new byte[(int)loaded];
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private void Publish(DesktopMediaState state)
    {
        if (_disposed) return;
        _state = state;
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Warn("SMTC StateChanged handler failed", ex);
        }
    }

    private GlobalSystemMediaTransportControlsSession RequireSession()
    {
        if (_disposed) throw new InvalidOperationException("Desktop media controls are closed.");
        var session = _session;
        if (session == null)
            throw new InvalidOperationException(NoSessionMessage);
        return session;
    }

    public async Task PlayPauseAsync()
    {
        var session = RequireSession();
        bool ok;
        try
        {
            ok = await session.TryTogglePlayPauseAsync();
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Spotify did not respond. Try again.", ex);
        }
        if (!ok) throw new InvalidOperationException("Spotify did not accept the play/pause command.");
        ScheduleRefresh();
    }

    public async Task NextAsync()
    {
        var session = RequireSession();
        bool ok;
        try
        {
            ok = await session.TrySkipNextAsync();
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Spotify did not respond. Try again.", ex);
        }
        if (!ok) throw new InvalidOperationException("Spotify did not accept the next-track command.");
        ScheduleRefresh();
    }

    public async Task PreviousAsync()
    {
        var session = RequireSession();
        bool ok;
        try
        {
            ok = await session.TrySkipPreviousAsync();
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Spotify did not respond. Try again.", ex);
        }
        if (!ok) throw new InvalidOperationException("Spotify did not accept the previous-track command.");
        ScheduleRefresh();
    }

    public async Task SeekAsync(int positionMs)
    {
        var session = RequireSession();
        var duration = _state.DurationMs;
        var clamped = Math.Max(0, positionMs);
        if (duration > 0) clamped = Math.Min(clamped, duration);

        bool ok;
        try
        {
            ok = await session.TryChangePlaybackPositionAsync(clamped * 10_000L);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Spotify did not respond to the seek command.", ex);
        }
        if (!ok) throw new InvalidOperationException("Spotify did not accept the seek command.");

        // Keep the slider steady while Spotify reports its new position.
        var old = _state;
        if (old.HasSession)
        {
            Publish(new DesktopMediaState
            {
                HasSession = old.HasSession,
                Title = old.Title,
                Artist = old.Artist,
                Album = old.Album,
                SourceAppId = old.SourceAppId,
                DurationMs = old.DurationMs,
                PositionMs = clamped,
                IsPlaying = old.IsPlaying,
                CanNext = old.CanNext,
                CanPrevious = old.CanPrevious,
                CanSeek = old.CanSeek,
                Shuffle = old.Shuffle,
                Repeat = old.Repeat,
                AlbumArt = old.AlbumArt
            });
        }
        ScheduleRefresh();
    }

    public async Task SetShuffleAsync(bool enabled)
    {
        var session = RequireSession();
        bool ok;
        try
        {
            ok = await session.TryChangeShuffleActiveAsync(enabled);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Spotify did not respond to the shuffle command.", ex);
        }
        if (!ok) throw new InvalidOperationException("Spotify did not accept the shuffle command.");
        ScheduleRefresh();
    }

    public async Task SetRepeatAsync(RepeatMode mode)
    {
        var session = RequireSession();
        var nativeMode = mode switch
        {
            RepeatMode.Track => MediaPlaybackAutoRepeatMode.Track,
            RepeatMode.Context => MediaPlaybackAutoRepeatMode.List,
            _ => MediaPlaybackAutoRepeatMode.None
        };

        bool ok;
        try
        {
            ok = await session.TryChangeAutoRepeatModeAsync(nativeMode);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Spotify did not respond to the repeat command.", ex);
        }
        if (!ok) throw new InvalidOperationException("Spotify did not accept the repeat command.");
        ScheduleRefresh();
    }

    private static RepeatMode MapRepeat(MediaPlaybackAutoRepeatMode? mode) => mode switch
    {
        MediaPlaybackAutoRepeatMode.Track => RepeatMode.Track,
        MediaPlaybackAutoRepeatMode.List => RepeatMode.Context,
        _ => RepeatMode.Off
    };

    private static string SafeSourceAppId(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.SourceAppUserModelId ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return "";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_manager != null) _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }
        catch
        {
            // Ignore shutdown failures from WinRT.
        }
        DetachSession(_session);
        _session = null;
        _manager = null;
        _state = new DesktopMediaState();
    }
}
