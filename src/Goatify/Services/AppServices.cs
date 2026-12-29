using Goatify.Infrastructure;
using Goatify.Services.Playback;
using Goatify.Services.Platform;
using Goatify.Services.Spotify;
using Goatify.Views.Widgets;

namespace Goatify.Services;

/// <summary>Owns all application services and their initialization order.</summary>
public sealed class AppServices : IDisposable
{
    public AppServices(bool demoMode)
    {
        IsDemoMode = demoMode;
        Settings = new SettingsService();
        Theme = new ThemeService(Settings);
        Artwork = new ArtworkService(Settings);
        Auth = new SpotifyAuthService(Settings, Settings.DataDirectory);
        Spotify = new SpotifyApiClient(Auth, Artwork, Settings);
        DesktopMedia = new SmtcService(Artwork);
        Soloist = new SoloistService(Settings);
        Engine = new GoatifyEngineService(Settings, Auth, Spotify, Soloist);
        Player = new PlayerState();
        Playback = new PlaybackService(Settings, Auth, Spotify, DesktopMedia, Theme, Artwork, Player, Engine, demoMode);
        Widgets = new WidgetManager(Settings, Player, Playback, Theme);
        Tray = new TrayService();
        Hotkeys = new HotkeyService();
        Startup = new StartupService();
    }

    public bool IsDemoMode { get; }
    public SettingsService Settings { get; }
    public ThemeService Theme { get; }
    public ArtworkService Artwork { get; }
    public SpotifyAuthService Auth { get; }
    public SpotifyApiClient Spotify { get; }
    public IDesktopMediaService DesktopMedia { get; }
    public SoloistService Soloist { get; }
    public GoatifyEngineService Engine { get; }
    public PlayerState Player { get; }
    public PlaybackService Playback { get; }
    public WidgetManager Widgets { get; }
    public TrayService Tray { get; }
    public HotkeyService Hotkeys { get; }
    public StartupService Startup { get; }

    public Task InitializationTask { get; private set; } = Task.CompletedTask;

    public Task InitializeAsync()
    {
        InitializationTask = InitializeCoreAsync();
        return InitializationTask;
    }

    private async Task InitializeCoreAsync()
    {
        try
        {
            await Auth.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Spotify auth initialization failed", ex);
        }

        try
        {
            await Playback.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Playback initialization failed", ex);
        }
    }

    public void Dispose()
    {
        try { Playback.Dispose(); } catch (Exception ex) { Log.Warn("Playback dispose failed", ex); }
        try { Engine.Dispose(); } catch (Exception ex) { Log.Warn("Engine dispose failed", ex); }
        try { Player.Dispose(); } catch { }
        try { Widgets.Dispose(); } catch (Exception ex) { Log.Warn("Widgets dispose failed", ex); }
        try { Tray.Dispose(); } catch { }
        try { Hotkeys.Dispose(); } catch { }
        try { DesktopMedia.Dispose(); } catch { }
        try { Auth.Dispose(); } catch { }
        try { Artwork.Dispose(); } catch { }
    }
}
