using System.Windows.Media;

namespace Goatify.Models;

public enum RepeatMode
{
    Off,
    Context,
    Track
}

public enum WidgetKind
{
    ControlWheel,
    Pill,
    CompactBar,
    AlbumCard
}

/// <summary>Snapshot of the active Spotify playback.</summary>
public sealed class NowPlaying
{
    public bool HasTrack { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string AlbumArtUrl { get; set; } = "";
    public ImageSource? AlbumArt { get; set; }
    public string TrackId { get; set; } = "";
    public string TrackUri { get; set; } = "";
    public string ContextUri { get; set; } = "";
    public int DurationMs { get; set; }
    public int ProgressMs { get; set; }
    public bool IsPlaying { get; set; }
    public bool Shuffle { get; set; }
    public RepeatMode Repeat { get; set; } = RepeatMode.Off;
    public int? VolumePercent { get; set; }
    public bool IsSaved { get; set; }
    public bool IsEpisode { get; set; }

    /// <summary>True when the track can be saved to the user's Liked Songs.</summary>
    public bool CanLike => HasTrack && !IsEpisode && !string.IsNullOrEmpty(TrackId);

    /// <summary>Stable identity used to detect track changes.</summary>
    public string TrackKey => HasTrack
        ? $"{(string.IsNullOrEmpty(TrackUri) ? TrackId : TrackUri)}\u001f{Title}\u001f{Artist}\u001f{Album}"
        : "";
}
