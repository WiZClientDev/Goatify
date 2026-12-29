using System.Windows.Media;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;

namespace Goatify.Services;

/// <summary>
/// Observable playback state shared by the main window and all desktop widgets.
/// A lightweight timer interpolates the progress between network refreshes.
/// </summary>
public sealed class PlayerState : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _timer;
    private NowPlaying _now = new();
    private string _source = "none";
    private string _trackKey = "";
    private DateTime _baseUtc = DateTime.UtcNow;
    private int _basePositionMs;
    private int _positionMs;
    private string _positionText = "0:00";
    private string _durationText = "0:00";

    public PlayerState()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            // Two updates per second are smooth enough for the progress bar and keep idle CPU low.
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _timer.Tick += (_, _) => Tick();
    }

    public NowPlaying Now => _now;

    /// <summary>"spotify" for the Web API, "desktop" for Windows media controls, "none" when idle.</summary>
    public string Source => _source;

    public bool HasTrack => _now.HasTrack;
    public bool IsIdle => !_now.HasTrack;
    public string Title => _now.Title;
    public string Artist => _now.Artist;
    public string Album => _now.Album;
    public string AlbumArtUrl => _now.AlbumArtUrl;
    public ImageSource? AlbumArt => _now.AlbumArt;
    public bool IsPlaying => _now.IsPlaying;
    public bool IsSaved => _now.IsSaved;
    public bool CanLike => _source == "spotify" && _now.CanLike;
    public bool IsSpotifySource => _source == "spotify";
    public bool IsDesktopSource => _source == "desktop";
    public bool Shuffle => _now.Shuffle;
    public bool IsShuffleOn => _now.Shuffle;
    public RepeatMode Repeat => _now.Repeat;
    public bool IsRepeatOn => _now.Repeat != RepeatMode.Off;
    public bool IsRepeatOne => _now.Repeat == RepeatMode.Track;
    public int? VolumePercent => _now.VolumePercent;
    public int DurationMs => _now.DurationMs;
    public bool CanSeek => _now.HasTrack && _now.DurationMs > 0;

    public int PositionMs => _positionMs;
    public double Progress => _now.DurationMs > 0 ? Math.Clamp(_positionMs / (double)_now.DurationMs, 0, 1) : 0;
    public string PositionText => _positionText;
    public string DurationText => _durationText;

    public string SourceBadge => _source switch
    {
        "spotify" => "Goatify Engine",
        "desktop" => "Spotify desktop",
        _ => ""
    };

    public string IdleTitle => "Nothing playing";
    public string IdleSubtitle => "Log in with Spotify to start listening.";

    /// <summary>Called by PlaybackService on the UI thread with a fresh snapshot.</summary>
    public void Apply(NowPlaying now, string source)
    {
        _now = now;
        _source = source;
        _trackKey = now.TrackKey;
        _basePositionMs = Math.Clamp(now.ProgressMs, 0, Math.Max(now.DurationMs, 0));
        _baseUtc = DateTime.UtcNow;
        _positionMs = _basePositionMs;
        _positionText = TimeUtil.Format(_positionMs);
        _durationText = TimeUtil.Format(_now.DurationMs);

        if (now.IsPlaying && now.HasTrack)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
        }

        OnAllPropertiesChanged();
    }

    public void UpdatePlaying(bool isPlaying)
    {
        _basePositionMs = _positionMs;
        _baseUtc = DateTime.UtcNow;
        _now.IsPlaying = isPlaying;
        if (isPlaying && _now.HasTrack)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
        // Notify all dependent properties (play glyph, hero state, equalizer, widgets).
        OnAllPropertiesChanged();
    }

    public void UpdateSaved(bool saved)
    {
        if (_now.IsSaved == saved) return;
        _now.IsSaved = saved;
        OnPropertyChanged(nameof(IsSaved));
    }

    public void UpdateShuffle(bool shuffle)
    {
        if (_now.Shuffle == shuffle) return;
        _now.Shuffle = shuffle;
        OnPropertyChanged(nameof(Shuffle));
        OnPropertyChanged(nameof(IsShuffleOn));
    }

    public void UpdateRepeat(RepeatMode repeat)
    {
        if (_now.Repeat == repeat) return;
        _now.Repeat = repeat;
        OnPropertyChanged(nameof(Repeat));
        OnPropertyChanged(nameof(IsRepeatOn));
        OnPropertyChanged(nameof(IsRepeatOne));
    }

    public void UpdateVolume(int? volume)
    {
        if (_now.VolumePercent == volume) return;
        _now.VolumePercent = volume;
        OnPropertyChanged(nameof(VolumePercent));
    }

    /// <summary>Optimistically moves the progress bar while a seek request is in flight.</summary>
    public void SetPosition(int positionMs)
    {
        _basePositionMs = Math.Clamp(positionMs, 0, Math.Max(_now.DurationMs, 0));
        _baseUtc = DateTime.UtcNow;
        _positionMs = _basePositionMs;
        OnPropertyChanged(nameof(PositionMs));
        OnPropertyChanged(nameof(Progress));
        var text = TimeUtil.Format(_positionMs);
        if (!string.Equals(text, _positionText, StringComparison.Ordinal))
        {
            _positionText = text;
            OnPropertyChanged(nameof(PositionText));
        }
    }

    private void Tick()
    {
        if (!_now.IsPlaying || !_now.HasTrack) return;
        var elapsed = (DateTime.UtcNow - _baseUtc).TotalMilliseconds;
        var next = (int)Math.Round(_basePositionMs + elapsed);
        if (_now.DurationMs > 0) next = Math.Min(next, _now.DurationMs);
        if (next == _positionMs) return;
        _positionMs = next;
        OnPropertyChanged(nameof(PositionMs));
        OnPropertyChanged(nameof(Progress));
        // The clock text only changes once per second; skip text layout on the other ticks.
        var text = TimeUtil.Format(next);
        if (!string.Equals(text, _positionText, StringComparison.Ordinal))
        {
            _positionText = text;
            OnPropertyChanged(nameof(PositionText));
        }
    }

    public void Dispose()
    {
        _timer.Stop();
    }
}
