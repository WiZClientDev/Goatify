namespace Goatify.Models;

/// <summary>A playable track (or podcast episode) shown in lists and cards.</summary>
public sealed class Track
{
    public string Id { get; set; } = "";
    public string Uri { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string AlbumArtUrl { get; set; } = "";
    public int DurationMs { get; set; }
    public bool IsEpisode { get; set; }

    public string DurationText => Infrastructure.TimeUtil.Format(DurationMs);
    public string Subtitle => string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist}  ·  {Album}";
}
