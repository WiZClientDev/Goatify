using System.Windows.Media;

namespace Goatify.Models;

/// <summary>State of the Spotify desktop app, read from Windows media controls.</summary>
public sealed class DesktopMediaState
{
    public bool HasSession { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string SourceAppId { get; set; } = "";
    public int DurationMs { get; set; }
    public int PositionMs { get; set; }
    public bool IsPlaying { get; set; }
    public bool CanNext { get; set; }
    public bool CanPrevious { get; set; }
    public bool CanSeek { get; set; }
    public bool Shuffle { get; set; }
    public RepeatMode Repeat { get; set; } = RepeatMode.Off;
    public ImageSource? AlbumArt { get; set; }
}
