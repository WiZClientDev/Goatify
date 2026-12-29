namespace Goatify.Models;

public sealed class UserProfile
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string Product { get; set; } = "";
    public string Country { get; set; } = "";

    public bool IsPremium => string.Equals(Product, "premium", StringComparison.OrdinalIgnoreCase);

    public string FirstName
    {
        get
        {
            var name = DisplayName.Trim();
            if (name.Length == 0) return "there";
            return name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        }
    }
}

public sealed class PlaylistSummary
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string Uri { get; set; } = "";
    public int TrackCount { get; set; }

    public string TrackCountText => TrackCount == 1 ? "1 track" : $"{TrackCount} tracks";
}

public sealed class AlbumSummary
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Artist { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string Uri { get; set; } = "";
    public string ReleaseYear { get; set; } = "";
}

public sealed class ArtistSummary
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string Uri { get; set; } = "";
}

public sealed class DeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsRestricted { get; set; }
    public int? VolumePercent { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Spotify device" : Name;
    public string TypeGlyph => Type.ToLowerInvariant() switch
    {
        "computer" => "\uE7F8",
        "smartphone" => "\uE8EA",
        "speaker" => "\uE7F5",
        "tv" => "\uE7F4",
        "game_console" => "\uE7FC",
        "cast_video" => "\uE7F4",
        _ => "\uE772"
    };
}

/// <summary>One page of a Spotify list endpoint.</summary>
public sealed class PagedResult<T>
{
    public List<T> Items { get; init; } = new();
    public int Total { get; init; }
    public int NextOffset { get; init; }
    public bool HasMore { get; init; }
}

public sealed class SearchResults
{
    public List<Track> Tracks { get; set; } = new();
    public List<PlaylistSummary> Playlists { get; set; } = new();
    public List<AlbumSummary> Albums { get; set; } = new();
    public List<ArtistSummary> Artists { get; set; } = new();

    public bool IsEmpty => Tracks.Count == 0 && Playlists.Count == 0 && Albums.Count == 0 && Artists.Count == 0;
}
