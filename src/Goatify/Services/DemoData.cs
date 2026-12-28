using Goatify.Models;

namespace Goatify.Services;

/// <summary>Original sample content used only when Goatify runs with the --demo flag.</summary>
public static class DemoData
{
    public const string Cover1 = "asset:Assets/Demo/cover1.jpg";
    public const string Cover2 = "asset:Assets/Demo/cover2.jpg";
    public const string Cover3 = "asset:Assets/Demo/cover3.jpg";
    public const string Cover4 = "asset:Assets/Demo/cover4.jpg";
    public const string Cover5 = "asset:Assets/Demo/cover5.jpg";
    public const string Cover6 = "asset:Assets/Demo/cover6.jpg";

    public static UserProfile Profile { get; } = new()
    {
        Id = "demo-user",
        DisplayName = "Alex Morgan",
        Product = "premium",
        Country = "DE",
        ImageUrl = ""
    };

    public static IReadOnlyList<Track> Tracks { get; } = new List<Track>
    {
        new() { Id = "demo-01", Uri = "spotify:track:demo-01", Title = "Velvet Skyline", Artist = "Nova Hart", Album = "Afterglow", AlbumArtUrl = Cover1, DurationMs = 222000 },
        new() { Id = "demo-02", Uri = "spotify:track:demo-02", Title = "Neon Tides", Artist = "Mira Sol", Album = "Coastal Static", AlbumArtUrl = Cover2, DurationMs = 248000 },
        new() { Id = "demo-03", Uri = "spotify:track:demo-03", Title = "Slow Motion", Artist = "The Paper Lanterns", Album = "Night Swim", AlbumArtUrl = Cover3, DurationMs = 198000 },
        new() { Id = "demo-04", Uri = "spotify:track:demo-04", Title = "Glasshouse", Artist = "Juniper Vale", Album = "Glasshouse", AlbumArtUrl = Cover4, DurationMs = 235000 },
        new() { Id = "demo-05", Uri = "spotify:track:demo-05", Title = "Golden Hour", Artist = "Atlas June", Album = "Parallel Lines", AlbumArtUrl = Cover5, DurationMs = 210000 },
        new() { Id = "demo-06", Uri = "spotify:track:demo-06", Title = "Low Orbit", Artist = "Kaito Grey", Album = "Satellite Hearts", AlbumArtUrl = Cover6, DurationMs = 262000 },
        new() { Id = "demo-07", Uri = "spotify:track:demo-07", Title = "Static Bloom", Artist = "Wren & Ivory", Album = "Soft Focus", AlbumArtUrl = Cover4, DurationMs = 185000 },
        new() { Id = "demo-08", Uri = "spotify:track:demo-08", Title = "Midnight Cinema", Artist = "Nova Hart", Album = "Afterglow", AlbumArtUrl = Cover1, DurationMs = 229000 },
        new() { Id = "demo-09", Uri = "spotify:track:demo-09", Title = "Paper Planes", Artist = "Mira Sol", Album = "Coastal Static", AlbumArtUrl = Cover2, DurationMs = 206000 },
        new() { Id = "demo-10", Uri = "spotify:track:demo-10", Title = "Tangerine Dream", Artist = "Atlas June", Album = "Parallel Lines", AlbumArtUrl = Cover5, DurationMs = 192000 },
        new() { Id = "demo-11", Uri = "spotify:track:demo-11", Title = "Undertow", Artist = "Kaito Grey", Album = "Satellite Hearts", AlbumArtUrl = Cover6, DurationMs = 238000 },
        new() { Id = "demo-12", Uri = "spotify:track:demo-12", Title = "Sunday Driver", Artist = "The Paper Lanterns", Album = "Night Swim", AlbumArtUrl = Cover3, DurationMs = 224000 }
    };

    public static IReadOnlyList<PlaylistSummary> Playlists { get; } = new List<PlaylistSummary>
    {
        new() { Id = "demo-pl-1", Uri = "spotify:playlist:demo-pl-1", Name = "Late Night Drive", Description = "Neon-lit roads and slow refrains.", ImageUrl = Cover1, OwnerName = "Goatify", TrackCount = 42 },
        new() { Id = "demo-pl-2", Uri = "spotify:playlist:demo-pl-2", Name = "Soft Focus", Description = "Gentle electronics for deep work.", ImageUrl = Cover4, OwnerName = "Goatify", TrackCount = 28 },
        new() { Id = "demo-pl-3", Uri = "spotify:playlist:demo-pl-3", Name = "Golden Hour", Description = "Warm chords for the last light.", ImageUrl = Cover5, OwnerName = "Goatify", TrackCount = 35 },
        new() { Id = "demo-pl-4", Uri = "spotify:playlist:demo-pl-4", Name = "Coastal Static", Description = "Salt air, analog synths, and open windows.", ImageUrl = Cover2, OwnerName = "Goatify", TrackCount = 24 },
        new() { Id = "demo-pl-5", Uri = "spotify:playlist:demo-pl-5", Name = "Orbit", Description = "Weightless synths for the space between.", ImageUrl = Cover6, OwnerName = "Goatify", TrackCount = 19 },
        new() { Id = "demo-pl-6", Uri = "spotify:playlist:demo-pl-6", Name = "Night Swim", Description = "After-hours pop with a cool pulse.", ImageUrl = Cover3, OwnerName = "Goatify", TrackCount = 31 }
    };

    public static IReadOnlyList<AlbumSummary> Albums { get; } = new List<AlbumSummary>
    {
        new() { Id = "demo-al-1", Uri = "spotify:album:demo-al-1", Name = "Afterglow", Artist = "Nova Hart", ImageUrl = Cover1, ReleaseYear = "2026" },
        new() { Id = "demo-al-2", Uri = "spotify:album:demo-al-2", Name = "Coastal Static", Artist = "Mira Sol", ImageUrl = Cover2, ReleaseYear = "2025" },
        new() { Id = "demo-al-3", Uri = "spotify:album:demo-al-3", Name = "Night Swim", Artist = "The Paper Lanterns", ImageUrl = Cover3, ReleaseYear = "2025" },
        new() { Id = "demo-al-4", Uri = "spotify:album:demo-al-4", Name = "Glasshouse", Artist = "Juniper Vale", ImageUrl = Cover4, ReleaseYear = "2026" },
        new() { Id = "demo-al-5", Uri = "spotify:album:demo-al-5", Name = "Parallel Lines", Artist = "Atlas June", ImageUrl = Cover5, ReleaseYear = "2024" },
        new() { Id = "demo-al-6", Uri = "spotify:album:demo-al-6", Name = "Satellite Hearts", Artist = "Kaito Grey", ImageUrl = Cover6, ReleaseYear = "2026" }
    };

    public static IReadOnlyList<ArtistSummary> Artists { get; } = new List<ArtistSummary>
    {
        new() { Id = "demo-ar-1", Uri = "spotify:artist:demo-ar-1", Name = "Nova Hart", ImageUrl = Cover1 },
        new() { Id = "demo-ar-2", Uri = "spotify:artist:demo-ar-2", Name = "Mira Sol", ImageUrl = Cover2 },
        new() { Id = "demo-ar-3", Uri = "spotify:artist:demo-ar-3", Name = "Juniper Vale", ImageUrl = Cover4 },
        new() { Id = "demo-ar-4", Uri = "spotify:artist:demo-ar-4", Name = "Kaito Grey", ImageUrl = Cover6 }
    };

    public static IReadOnlyList<DeviceInfo> Devices { get; } = new List<DeviceInfo>
    {
        new() { Id = "demo-device-1", Name = "This PC", Type = "Computer", IsActive = true, VolumePercent = 72 },
        new() { Id = "demo-device-2", Name = "Living Room speaker", Type = "Speaker", IsActive = false, VolumePercent = 45 },
        new() { Id = "demo-device-3", Name = "Pixel phone", Type = "Smartphone", IsActive = false, VolumePercent = 60 }
    };

    public static List<Track> SavedTracks => Tracks.Where((_, i) => i % 2 == 0).ToList();
    public static List<Track> RecentlyPlayed => Tracks.Take(6).Reverse().ToList();
    public static List<Track> TopTracks => Tracks.Skip(1).Take(6).ToList();

    public static NowPlaying CreateNowPlaying()
    {
        var track = Tracks[0];
        return new NowPlaying
        {
            HasTrack = true,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            AlbumArtUrl = track.AlbumArtUrl,
            TrackId = track.Id,
            TrackUri = track.Uri,
            DurationMs = track.DurationMs,
            ProgressMs = 84000,
            IsPlaying = true,
            Shuffle = false,
            Repeat = RepeatMode.Context,
            VolumePercent = 72,
            IsSaved = true
        };
    }

    public static List<Track> GetPlaylistTracks(PlaylistSummary playlist)
    {
        var index = 0;
        for (var i = 0; i < Playlists.Count; i++)
        {
            if (Playlists[i].Id == playlist.Id) { index = i; break; }
        }
        return Enumerable.Range(0, 8).Select(i => Tracks[(index * 2 + i) % Tracks.Count]).ToList();
    }

    public static SearchResults Search(string query)
    {
        var results = new SearchResults();
        if (string.IsNullOrWhiteSpace(query)) return results;
        var q = query.Trim();
        bool Match(string? text) => (text ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);

        results.Tracks = Tracks.Where(t => Match(t.Title) || Match(t.Artist) || Match(t.Album)).Take(8).ToList();
        results.Playlists = Playlists.Where(p => Match(p.Name) || Match(p.Description)).Take(6).ToList();
        results.Albums = Albums.Where(a => Match(a.Name) || Match(a.Artist)).Take(6).ToList();
        results.Artists = Artists.Where(a => Match(a.Name)).Take(6).ToList();
        return results;
    }
}
