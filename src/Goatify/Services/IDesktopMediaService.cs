using Goatify.Models;

namespace Goatify.Services;

/// <summary>Controls the Spotify desktop app through Windows System Media Transport Controls.</summary>
public interface IDesktopMediaService : IDisposable
{
    bool IsAvailable { get; }
    DesktopMediaState State { get; }
    event EventHandler? StateChanged;

    Task InitializeAsync();
    Task PlayPauseAsync();
    Task NextAsync();
    Task PreviousAsync();
    Task SeekAsync(int positionMs);
    Task SetShuffleAsync(bool enabled);
    Task SetRepeatAsync(RepeatMode mode);
}
