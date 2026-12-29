using System.Windows;
using System.Windows.Media;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services.Playback;
using Goatify.Services.Platform;
using Goatify.Services.Spotify;

namespace Goatify.Services;

/// <summary>
/// Single source of truth for playback. A signed-in user plays through Goatify's own embedded
/// engine (librespot), so the Spotify desktop app is not needed. If nobody is signed in, an
/// external Spotify desktop session is used as a passive fallback through Windows media controls.
/// Demo mode runs entirely in memory.
/// </summary>
public sealed class PlaybackService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly SpotifyAuthService _auth;
    private readonly SpotifyApiClient _api;
    private readonly IDesktopMediaService _desktop;
    private readonly ThemeService _theme;
    private readonly ArtworkService _artwork;
    private readonly PlayerState _player;
    private readonly GoatifyEngineService _engine;
    private readonly bool _demoMode;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _engineOps = new(1, 1);
    private readonly SemaphoreSlim _desktopInitGate = new(1, 1);
    private bool _desktopInitTried;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, bool> _savedCache = new(StringComparer.Ordinal);
    private readonly object _savedGate = new();

    private NowPlaying _current = new();
    private string _source = "none";
    private string _ambientKey = "";
    private ImageSource? _ambientArt;
    private bool _disposed;

    // Explicit user device choice. When false, Goatify uses its embedded engine.
    private bool _useExternalDevice;
    private string? _externalDeviceId;
    private DateTime _nextEngineRetryUtc = DateTime.MinValue;
    private TimeSpan _engineRetryDelay = TimeSpan.FromSeconds(10);
    private bool _audioKeyNoticeShown;
    private DateTime _rateLimitedUntilUtc = DateTime.MinValue;
    private bool _rateLimitLogged;

    // Songs left after the current 100-URI play window (long lists such as Liked Songs).
    private readonly object _windowGate = new();
    private List<string> _windowRemaining = new();
    private string _windowLastUri = "";
    private bool _windowAdvancing;

    // Demo mode state
    private NowPlaying _demoState = new();
    private int _demoIndex;

    public PlaybackService(
        SettingsService settings,
        SpotifyAuthService auth,
        SpotifyApiClient api,
        IDesktopMediaService desktop,
        ThemeService theme,
        ArtworkService artwork,
        PlayerState player,
        GoatifyEngineService engine,
        bool demoMode = false)
    {
        _settings = settings;
        _auth = auth;
        _api = api;
        _desktop = desktop;
        _theme = theme;
        _artwork = artwork;
        _player = player;
        _engine = engine;
        _demoMode = demoMode;
    }

    public NowPlaying Current => _current;
    public string Source => _source;
    public bool IsSpotifySource => _source == "spotify";
    public bool IsDemoMode => _demoMode;
    public bool IsSpotifyConnected => _auth.IsAuthenticated;

    /// <summary>Raised on the UI thread with a short, user-friendly message.</summary>
    public event EventHandler<string>? UserMessage;
    public event EventHandler? Changed;

    public async Task InitializeAsync()
    {
        if (_demoMode)
        {
            await SetupDemoAsync();
            return;
        }

        _auth.AuthStateChanged += OnAuthStateChanged;
        _desktop.StateChanged += OnDesktopStateChanged;
        _engine.StatusChanged += OnEngineStatusChanged;

        try
        {
            await InitializeDesktopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("Desktop media initialization failed", ex);
        }

        if (_auth.IsAuthenticated)
        {
            _nextEngineRetryUtc = DateTime.MinValue;
            _ = StartEngineAfterLoginAsync(_cts.Token);
        }

        await RefreshAsync();
        _ = PollLoopAsync(_cts.Token);
    }

    /// <summary>
    /// The Windows media fallback is only used when no Spotify account is signed in.
    /// Skip its WinRT setup for signed-in sessions to keep startup work and memory low.
    /// </summary>
    private async Task InitializeDesktopAsync()
    {
        if (_desktopInitTried || _demoMode || _disposed || _auth.IsAuthenticated) return;
        await _desktopInitGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_desktopInitTried || _disposed || _auth.IsAuthenticated) return;
            _desktopInitTried = true;
            await _desktop.InitializeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("Desktop media initialization failed", ex);
        }
        finally
        {
            _desktopInitGate.Release();
        }
    }

    // ---------------------------------------------------------------------
    // Engine lifecycle
    // ---------------------------------------------------------------------

    /// <summary>Starts the embedded engine if needed and returns its Connect device id, or null.</summary>
    private async Task<string?> StartEngineAfterLoginAsync(CancellationToken ct, bool rotateOnTimeout = true)
    {
        // The engine becomes visible in Spotify's device list through the Web API, so wait for
        // the library login before starting it.
        if (_demoMode || _disposed || !_auth.IsAuthenticated || !_auth.HasApiAccess) return null;

        await _engineOps.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || !_auth.IsAuthenticated || !_auth.HasApiAccess) return null;
            if (_engine.IsRunning && _engine.DeviceId != null)
            {
                ResetEngineBackoff();
                return _engine.DeviceId;
            }

            if (!_engine.IsRunning)
            {
                var started = await _engine.StartAsync(ct).ConfigureAwait(false);
                if (!started)
                {
                    ScheduleEngineRetry();
                    return null;
                }
            }

            var id = await _engine.EnsureDeviceAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (id == null && _engine.DeviceLookupFailed)
            {
                // Spotify's Web API is rate-limited or unreachable. Keep the engine running and retry later.
                ScheduleEngineRetry();
                return null;
            }
            // Spotify Soloist keeps its own session, so it never needs a token rotation. Keep the
            // process running while the user pairs it once in the Spotify app.
            if (id == null && rotateOnTimeout && !_engine.AuthRejected && !_engine.UsingSoloist &&
                (_engine.IsRunning || _engine.HasCachedCredentials))
            {
                // The engine is up without a Connect device, or it exited after startup with stale
                // cached credentials. Restart once with a fresh token.
                var restarted = await _engine.RestartWithFreshTokenAsync(ct).ConfigureAwait(false);
                if (restarted)
                {
                    id = await _engine.EnsureDeviceAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                }
            }

            if (id == null) ScheduleEngineRetry();
            else ResetEngineBackoff();
            return id;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn("Starting the Goatify engine failed", ex);
            return null;
        }
        finally
        {
            _engineOps.Release();
        }
    }

    private async Task<string?> EnsureEngineForPlaybackAsync(bool notifyOnFailure, CancellationToken ct)
    {
        if (!_auth.IsAuthenticated)
        {
            if (notifyOnFailure) Notify("Connect your Spotify account in Settings to play songs inside Goatify.");
            return null;
        }

        if (!_auth.HasApiAccess)
        {
            if (notifyOnFailure) Notify("Finish the Spotify library login in Settings so Goatify can start your player.");
            return null;
        }

        var id = await StartEngineAfterLoginAsync(ct, rotateOnTimeout: true).ConfigureAwait(false);
        if (id != null) return id;

        if (notifyOnFailure)
        {
            var message = _engine.LastError;
            if (!_auth.HasStreamingScope)
                message = "Reconnect your Spotify account in Settings so Goatify can stream music in the app.";
            if (string.IsNullOrWhiteSpace(message))
                message = "The Goatify player could not start. Make sure Spotify Premium is active and try again.";
            Notify(message);
        }
        return null;
    }

    private async Task<string?> RestartEngineForPlaybackAsync(CancellationToken ct)
    {
        await _engineOps.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || !_auth.IsAuthenticated) return null;
            var restarted = await _engine.RestartWithFreshTokenAsync(ct).ConfigureAwait(false);
            if (!restarted) return null;
            return await _engine.EnsureDeviceAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn("Restarting the Goatify engine failed", ex);
            return null;
        }
        finally
        {
            _engineOps.Release();
        }
    }

    /// <summary>Restarts the local player so a new player choice (for example Spotify Soloist) takes effect.</summary>
    public async Task RestartEngineAsync()
    {
        if (_demoMode || _disposed) return;
        await _engineOps.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await _engine.StopAsync().ConfigureAwait(false);
            ResetEngineBackoff();
            _nextEngineRetryUtc = DateTime.MinValue;
        }
        catch (Exception ex)
        {
            Log.Warn("Restarting the Goatify engine failed", ex);
        }
        finally
        {
            _engineOps.Release();
        }
        if (!_auth.IsAuthenticated || !_auth.HasApiAccess) return;
        var id = await StartEngineAfterLoginAsync(_cts.Token).ConfigureAwait(false);
        if (id != null) ScheduleRefresh(120);
    }

    private async Task StopEngineAndForgetLoginAsync()
    {
        await _engineOps.WaitAsync().ConfigureAwait(false);
        try
        {
            await _engine.StopAsync().ConfigureAwait(false);
            _engine.DeleteCache();
            _engine.ForgetSoloistLogin();
        }
        catch (Exception ex)
        {
            Log.Warn("Stopping the Goatify engine failed", ex);
        }
        finally
        {
            _engineOps.Release();
        }
    }

    private async Task<bool> ActivateEngineAsync(CancellationToken ct)
    {
        var id = await EnsureEngineForPlaybackAsync(false, ct).ConfigureAwait(false);
        if (id == null) return false;
        try
        {
            var devices = await _api.GetDevicesAsync(ct).ConfigureAwait(false);
            var active = devices.FirstOrDefault(d => d.IsActive);
            if (active != null && string.Equals(active.Id, id, StringComparison.Ordinal))
            {
                _useExternalDevice = false;
                _externalDeviceId = null;
                return true;
            }
            await _api.TransferPlaybackAsync(id, play: false, ct).ConfigureAwait(false);
            _useExternalDevice = false;
            _externalDeviceId = null;
            await Task.Delay(350, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not activate the Goatify engine device", ex);
            return false;
        }
    }

    private void OnEngineStatusChanged(object? sender, EventArgs e)
    {
        if (_disposed || _demoMode || !_auth.IsAuthenticated) return;
        if (_engine.AudioKeysRefused)
        {
            if (!_audioKeyNoticeShown)
            {
                _audioKeyNoticeShown = true;
                Notify(_engine.LastError ?? "Spotify refused the audio key for this account. Set up Spotify Soloist in Settings.");
            }
        }
        else
        {
            _audioKeyNoticeShown = false;
        }
        if (_engine.DeviceId != null && _engine.IsRunning)
        {
            ResetEngineBackoff();
            ScheduleRefresh(120);
        }
        else if (!_engine.IsRunning && _nextEngineRetryUtc == DateTime.MinValue)
        {
            // The engine stopped unexpectedly: try again soon instead of waiting for the next login.
            _nextEngineRetryUtc = DateTime.UtcNow.AddSeconds(5);
        }
    }

    private void ResetEngineBackoff()
    {
        _engineRetryDelay = TimeSpan.FromSeconds(10);
        _nextEngineRetryUtc = DateTime.MinValue;
    }

    private void ScheduleEngineRetry()
    {
        _nextEngineRetryUtc = DateTime.UtcNow + _engineRetryDelay;
        _engineRetryDelay = TimeSpan.FromSeconds(Math.Min(180, _engineRetryDelay.TotalSeconds * 2));
    }

    // ---------------------------------------------------------------------
    // State refresh
    // ---------------------------------------------------------------------

    public async Task RefreshAsync()
    {
        if (_demoMode || _disposed) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            if (_auth.IsAuthenticated)
            {
                if (!_auth.HasApiAccess)
                {
                    // The library login is still missing, so the Web API cannot be used yet.
                    if (_current.HasTrack || _source != "none") ApplyOnUi(new NowPlaying(), "none");
                    return;
                }
                try
                {
                    var now = await _api.GetPlaybackAsync(_cts.Token).ConfigureAwait(false);
                    _rateLimitLogged = false;
                    if (now is { HasTrack: true })
                    {
                        if (now.AlbumArt == null && !string.IsNullOrWhiteSpace(now.AlbumArtUrl))
                            now.AlbumArt = await _artwork.GetAsync(now.AlbumArtUrl, 512, _cts.Token).ConfigureAwait(false);
                        await PopulateSavedAsync(now).ConfigureAwait(false);
                        var advance = TryBeginWindowAdvance(now);
                        ApplyOnUi(now, "spotify");
                        if (advance) _ = AdvanceWindowAsync();
                        return;
                    }

                    // Signed in, but Spotify has no active playback. Show a clean idle state.
                    if (_current.HasTrack || _source != "none") ApplyOnUi(new NowPlaying(), "none");
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SpotifyApiException ex) when (ex.IsNoActiveDevice || ex.StatusCode == 404)
                {
                    if (_current.HasTrack || _source != "none") ApplyOnUi(new NowPlaying(), "none");
                    return;
                }
                catch (SpotifyApiException ex) when (ex.IsRateLimited)
                {
                    // Back off instead of flooding the log; Spotify tells us when to try again.
                    var wait = Math.Clamp(ex.RetryAfterSeconds > 0 ? ex.RetryAfterSeconds : 30, 10, 300);
                    _rateLimitedUntilUtc = DateTime.UtcNow.AddSeconds(wait);
                    if (!_rateLimitLogged)
                    {
                        _rateLimitLogged = true;
                        Log.Warn($"Spotify asked Goatify to slow down; pausing playback refresh for {wait} s.");
                    }
                    if (_current.HasTrack) return;
                }
                catch (Exception ex)
                {
                    Log.Warn("Spotify playback refresh failed", ex);
                    if (_current.HasTrack) return;
                    // Fall through to the passive desktop fallback only when we have nothing to show.
                }
            }

            SyncFromDesktopCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PopulateSavedAsync(NowPlaying now)
    {
        if (!now.CanLike) return;
        bool hasCached;
        bool cached;
        lock (_savedGate) hasCached = _savedCache.TryGetValue(now.TrackId, out cached);
        if (hasCached)
        {
            now.IsSaved = cached;
            return;
        }
        try
        {
            var saved = await _api.IsTrackSavedAsync(now.TrackId, _cts.Token).ConfigureAwait(false);
            lock (_savedGate) _savedCache[now.TrackId] = saved;
            now.IsSaved = saved;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not read saved state", ex);
        }
    }

    private void SyncFromDesktopCore()
    {
        var state = _desktop.State;
        if (!state.HasSession || string.IsNullOrWhiteSpace(state.Title))
        {
            if (_current.HasTrack || _source != "none") ApplyOnUi(new NowPlaying(), "none");
            return;
        }

        ApplyOnUi(new NowPlaying
        {
            HasTrack = true,
            Title = state.Title,
            Artist = string.IsNullOrWhiteSpace(state.Artist) ? "Spotify" : state.Artist,
            Album = state.Album,
            AlbumArt = state.AlbumArt,
            DurationMs = state.DurationMs,
            ProgressMs = state.PositionMs,
            IsPlaying = state.IsPlaying,
            Shuffle = state.Shuffle,
            Repeat = state.Repeat,
            VolumePercent = null,
            IsSaved = false
        }, "desktop");
    }

    private void ApplyOnUi(NowPlaying now, string source)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => Apply(now, source));
            return;
        }
        Apply(now, source);
    }

    private void Apply(NowPlaying now, string source)
    {
        if (_disposed) return;
        if (now.AlbumArt == null && now.HasTrack && now.TrackKey == _current.TrackKey)
            now.AlbumArt = _current.AlbumArt;

        var effectiveSource = now.HasTrack ? source : "none";
        _current = now;
        _source = effectiveSource;

        var key = now.TrackKey;
        if (!string.Equals(key, _ambientKey, StringComparison.Ordinal) || !ReferenceEquals(now.AlbumArt, _ambientArt))
        {
            _ambientKey = key;
            _ambientArt = now.AlbumArt;
            _theme.ApplyAmbient(now.AlbumArt);
        }

        _player.Apply(now, effectiveSource);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delayMs = 8000;
                if (_auth.IsAuthenticated)
                {
                    // Keep Web API calls light: personal Spotify apps have a small request budget.
                    // The progress bar moves on its own timer, so a 3 s refresh still looks smooth.
                    var engineReady = _engine.IsRunning && _engine.DeviceId != null;
                    if (!_auth.HasApiAccess) delayMs = 8000;
                    else if (engineReady && _source == "spotify" && _current.IsPlaying) delayMs = 3000;
                    else if (engineReady && _source == "spotify" && _current.HasTrack) delayMs = 5000;
                    else if (engineReady) delayMs = 8000;
                    else if (_engine.IsRunning) delayMs = 3000;
                    else delayMs = 6000;
                }
                else if (_desktop.IsAvailable)
                {
                    delayMs = 5000;
                }

                await Task.Delay(delayMs, ct).ConfigureAwait(false);

                var needsEngine = !_engine.IsRunning || _engine.DeviceId == null;
                // After a hard credential rejection, wait for the user to reconnect instead of retrying.
                if (_auth.IsAuthenticated && _auth.HasApiAccess && needsEngine && !_engine.AuthRejected &&
                    DateTime.UtcNow >= _nextEngineRetryUtc && _engineOps.CurrentCount > 0)
                {
                    // Guard against overlapping starts; StartEngineAfterLoginAsync sets the real delay.
                    _nextEngineRetryUtc = DateTime.UtcNow.AddSeconds(15);
                    _ = StartEngineAfterLoginAsync(ct);
                }

                if (DateTime.UtcNow >= _rateLimitedUntilUtc)
                {
                    await RefreshAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            Log.Error("Playback poll loop stopped unexpectedly", ex);
        }
    }

    private void OnAuthStateChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            lock (_savedGate) _savedCache.Clear();
            _useExternalDevice = false;
            _externalDeviceId = null;
            _rateLimitedUntilUtc = DateTime.MinValue;
            _rateLimitLogged = false;
            ClearWindowContinuation();

            if (_auth.IsAuthenticated)
            {
                ResetEngineBackoff();
                _ = HandleConnectedAsync();
            }
            else
            {
                _ = HandleDisconnectedAsync();
            }
        });
    }

    private async Task HandleConnectedAsync()
    {
        await StartEngineAfterLoginAsync(_cts.Token).ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
    }

    private async Task HandleDisconnectedAsync()
    {
        await StopEngineAndForgetLoginAsync().ConfigureAwait(false);
        await InitializeDesktopAsync().ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
    }

    private void OnDesktopStateChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_disposed || _demoMode) return;
            if (_auth.IsAuthenticated) return;
            SyncFromDesktopCore();
        });
    }

    private void ScheduleRefresh(int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, _cts.Token).ConfigureAwait(false);
                if (!_disposed) await RefreshAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.Warn("Scheduled playback refresh failed", ex);
            }
        });
    }

    // ---------------------------------------------------------------------
    // Playback commands
    // ---------------------------------------------------------------------

    public async Task PlayPauseAsync()
    {
        if (_demoMode)
        {
            DemoPlayPause();
            return;
        }

        if (!_auth.IsAuthenticated)
        {
            await DesktopPlayPauseAsync();
            return;
        }

        var wasPlaying = _player.IsPlaying;
        try
        {
            _player.UpdatePlaying(!wasPlaying);
            if (wasPlaying)
            {
                await _api.PauseAsync(ct: _cts.Token).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await _api.PlayAsync(ct: _cts.Token).ConfigureAwait(false);
                }
                catch (SpotifyApiException ex) when (ex.IsNoActiveDevice || ex.StatusCode == 404)
                {
                    var id = await EnsureEngineForPlaybackAsync(true, _cts.Token).ConfigureAwait(false);
                    if (id == null)
                    {
                        _player.UpdatePlaying(wasPlaying);
                        ScheduleRefresh(100);
                        return;
                    }
                    await _api.TransferPlaybackAsync(id, play: true, _cts.Token).ConfigureAwait(false);
                    _useExternalDevice = false;
                    _externalDeviceId = null;
                }
            }
            ScheduleRefresh(350);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _player.UpdatePlaying(wasPlaying);
            ReportCommandError(ex, "Could not change playback.");
            ScheduleRefresh(100);
        }
    }

    private async Task DesktopPlayPauseAsync()
    {
        if (_desktop.IsAvailable && _desktop.State.HasSession)
        {
            try
            {
                if (_desktop.State.IsPlaying) await _desktop.PlayPauseAsync().ConfigureAwait(false);
                else await _desktop.PlayPauseAsync().ConfigureAwait(false);
                ScheduleRefresh(350);
            }
            catch (Exception ex)
            {
                ReportCommandError(ex, "Could not control Spotify on this PC.");
            }
            return;
        }

        Notify("Connect your Spotify account in Settings to play songs in Goatify.");
    }

    private async Task RunTransportAsync(Func<Task> command, string fallback, string? notSignedInMessage = null)
    {
        if (!_auth.IsAuthenticated)
        {
            Notify(notSignedInMessage ?? "Connect your Spotify account in Settings to control playback in Goatify.");
            return;
        }

        try
        {
            try
            {
                await command().ConfigureAwait(false);
            }
            catch (SpotifyApiException ex) when (ex.IsNoActiveDevice || ex.StatusCode == 404)
            {
                if (!await ActivateEngineAsync(_cts.Token).ConfigureAwait(false)) throw;
                await command().ConfigureAwait(false);
            }
            ScheduleRefresh(420);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportCommandError(ex, fallback);
            ScheduleRefresh(120);
        }
    }

    public Task NextAsync()
    {
        if (_demoMode) return DemoSkipAsync(1);
        if (!_auth.IsAuthenticated && _desktop.IsAvailable && _desktop.State.HasSession)
        {
            return DesktopTransportAsync(() => _desktop.NextAsync(), "Could not skip to the next track.");
        }
        if (TryBeginWindowAdvance(_current, fromSkip: true))
        {
            return AdvanceWindowAsync();
        }
        return RunTransportAsync(() => _api.NextAsync(ct: _cts.Token), "Could not skip to the next track.",
            "Connect your Spotify account in Settings to skip songs in Goatify.");
    }

    public Task PreviousAsync()
    {
        if (_demoMode) return DemoSkipAsync(-1);
        if (!_auth.IsAuthenticated && _desktop.IsAvailable && _desktop.State.HasSession)
        {
            return DesktopTransportAsync(() => _desktop.PreviousAsync(), "Could not go to the previous track.");
        }
        return RunTransportAsync(() => _api.PreviousAsync(ct: _cts.Token), "Could not go to the previous track.",
            "Connect your Spotify account in Settings to skip songs in Goatify.");
    }

    private async Task DesktopTransportAsync(Func<Task> command, string fallback)
    {
        try
        {
            await command().ConfigureAwait(false);
            ScheduleRefresh(350);
        }
        catch (Exception ex)
        {
            ReportCommandError(ex, fallback);
        }
    }

    public async Task SeekAsync(int positionMs)
    {
        var duration = _player.DurationMs;
        if (duration <= 0) return;
        positionMs = Math.Clamp(positionMs, 0, duration);
        RunOnUi(() => _player.SetPosition(positionMs));

        if (_demoMode)
        {
            _demoState.ProgressMs = positionMs;
            return;
        }

        if (!_auth.IsAuthenticated)
        {
            if (_desktop.IsAvailable && _desktop.State.HasSession)
            {
                try
                {
                    await _desktop.SeekAsync(positionMs).ConfigureAwait(false);
                    ScheduleRefresh(300);
                }
                catch (Exception ex)
                {
                    ReportCommandError(ex, "Could not seek in this track.");
                }
            }
            return;
        }

        try
        {
            try
            {
                await _api.SeekAsync(positionMs, ct: _cts.Token).ConfigureAwait(false);
            }
            catch (SpotifyApiException ex) when (ex.IsNoActiveDevice || ex.StatusCode == 404)
            {
                if (!await ActivateEngineAsync(_cts.Token).ConfigureAwait(false)) throw;
                await _api.SeekAsync(positionMs, ct: _cts.Token).ConfigureAwait(false);
            }
            ScheduleRefresh(300);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportCommandError(ex, "Could not seek in this track.");
            ScheduleRefresh(100);
        }
    }

    public async Task SetShuffleAsync(bool enabled)
    {
        if (_demoMode)
        {
            _demoState.Shuffle = enabled;
            RunOnUi(() => _player.UpdateShuffle(enabled));
            return;
        }

        var previous = _player.Shuffle;
        RunOnUi(() => _player.UpdateShuffle(enabled));
        if (_auth.IsAuthenticated)
        {
            try
            {
                await _api.SetShuffleAsync(enabled, PreferredDeviceId(), _cts.Token).ConfigureAwait(false);
                ScheduleRefresh(300);
            }
            catch (Exception ex)
            {
                RunOnUi(() => _player.UpdateShuffle(previous));
                ReportCommandError(ex, "Could not change shuffle.");
            }
        }
        else if (_desktop.IsAvailable && _desktop.State.HasSession)
        {
            try
            {
                await _desktop.SetShuffleAsync(enabled).ConfigureAwait(false);
                ScheduleRefresh(250);
            }
            catch (Exception ex)
            {
                RunOnUi(() => _player.UpdateShuffle(previous));
                ReportCommandError(ex, "Could not change shuffle.");
            }
        }
        else
        {
            RunOnUi(() => _player.UpdateShuffle(previous));
            Notify("Connect your Spotify account in Settings to change shuffle.");
        }
    }

    public async Task SetRepeatAsync(RepeatMode mode)
    {
        if (_demoMode)
        {
            _demoState.Repeat = mode;
            RunOnUi(() => _player.UpdateRepeat(mode));
            return;
        }

        var previous = _player.Repeat;
        RunOnUi(() => _player.UpdateRepeat(mode));
        if (_auth.IsAuthenticated)
        {
            try
            {
                await _api.SetRepeatAsync(mode, PreferredDeviceId(), _cts.Token).ConfigureAwait(false);
                ScheduleRefresh(300);
            }
            catch (Exception ex)
            {
                RunOnUi(() => _player.UpdateRepeat(previous));
                ReportCommandError(ex, "Could not change repeat.");
            }
        }
        else if (_desktop.IsAvailable && _desktop.State.HasSession)
        {
            try
            {
                await _desktop.SetRepeatAsync(mode).ConfigureAwait(false);
                ScheduleRefresh(250);
            }
            catch (Exception ex)
            {
                RunOnUi(() => _player.UpdateRepeat(previous));
                ReportCommandError(ex, "Could not change repeat.");
            }
        }
        else
        {
            RunOnUi(() => _player.UpdateRepeat(previous));
            Notify("Connect your Spotify account in Settings to change repeat.");
        }
    }

    private string? PreferredDeviceId()
    {
        if (_useExternalDevice) return _externalDeviceId;
        return _engine.IsRunning ? _engine.DeviceId : null;
    }

    public async Task SetVolumeAsync(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (_demoMode)
        {
            _demoState.VolumePercent = percent;
            RunOnUi(() => _player.UpdateVolume(percent));
            return;
        }

        if (!_auth.IsAuthenticated)
        {
            Notify("Connect your Spotify account in Settings to control volume in Goatify.");
            return;
        }

        var previous = _player.VolumePercent;
        RunOnUi(() => _player.UpdateVolume(percent));
        try
        {
            try
            {
                await _api.SetVolumeAsync(percent, PreferredDeviceId(), _cts.Token).ConfigureAwait(false);
            }
            catch (SpotifyApiException ex) when (ex.IsNoActiveDevice || ex.StatusCode == 404)
            {
                if (!await ActivateEngineAsync(_cts.Token).ConfigureAwait(false)) throw;
                await _api.SetVolumeAsync(percent, PreferredDeviceId(), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() => _player.UpdateVolume(previous));
            ReportCommandError(ex, "Could not change the volume.");
            ScheduleRefresh(100);
        }
    }

    public async Task ToggleSavedAsync()
    {
        if (_demoMode)
        {
            _demoState.IsSaved = !_player.IsSaved;
            RunOnUi(() => _player.UpdateSaved(_demoState.IsSaved));
            return;
        }

        if (!_auth.IsAuthenticated || !_current.CanLike)
        {
            Notify("Connect your Spotify account to like songs.");
            return;
        }

        var trackId = _current.TrackId;
        var target = !_player.IsSaved;
        RunOnUi(() => _player.UpdateSaved(target));
        try
        {
            var ok = await _api.SetTrackSavedAsync(trackId, target, _cts.Token).ConfigureAwait(false);
            if (ok)
            {
                lock (_savedGate) _savedCache[trackId] = target;
            }
            else
            {
                RunOnUi(() => _player.UpdateSaved(!target));
                Notify("Spotify did not accept that change. Try again.");
            }
        }
        catch (Exception ex)
        {
            RunOnUi(() => _player.UpdateSaved(!target));
            ReportCommandError(ex, "Could not update Liked Songs.");
        }
    }

    public async Task TransferToDeviceAsync(string deviceId, bool play = true)
    {
        if (_demoMode || string.IsNullOrWhiteSpace(deviceId)) return;
        if (!_auth.IsAuthenticated)
        {
            Notify("Connect your Spotify account to switch devices.");
            return;
        }
        try
        {
            await _api.TransferPlaybackAsync(deviceId, play, _cts.Token).ConfigureAwait(false);
            var engineId = _engine.DeviceId;
            _useExternalDevice = !(engineId != null && string.Equals(engineId, deviceId, StringComparison.Ordinal));
            _externalDeviceId = _useExternalDevice ? deviceId : null;
            await Task.Delay(800, _cts.Token).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportCommandError(ex, "Could not switch to that device.");
        }
    }

    public Task TransferToDeviceAsync(DeviceInfo device, bool play = true)
        => TransferToDeviceAsync(device.Id, play);

    private async Task StartOnEngineAsync(Func<string, Task> start, string fallback)
    {
        if (!_auth.IsAuthenticated)
        {
            Notify("Connect your Spotify account in Settings to play songs inside Goatify.");
            return;
        }

        try
        {
            var id = await EnsureEngineForPlaybackAsync(true, _cts.Token).ConfigureAwait(false);
            if (id == null) return;

            try
            {
                await start(id).ConfigureAwait(false);
            }
            catch (SpotifyApiException ex) when (ex.IsNoActiveDevice || ex.StatusCode is 404 or 400)
            {
                // The engine's Connect device can expire silently. Restart once and retry.
                var freshId = await RestartEngineForPlaybackAsync(_cts.Token).ConfigureAwait(false);
                if (freshId == null)
                {
                    ReportCommandError(ex, fallback);
                    return;
                }
                if (!string.Equals(freshId, id, StringComparison.Ordinal))
                {
                    await _api.TransferPlaybackAsync(freshId, play: false, _cts.Token).ConfigureAwait(false);
                    await Task.Delay(250, _cts.Token).ConfigureAwait(false);
                }
                await start(freshId).ConfigureAwait(false);
            }

            _useExternalDevice = false;
            _externalDeviceId = null;
            await Task.Delay(450, _cts.Token).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportCommandError(ex, fallback);
        }
    }

    /// <summary>Plays a track from a visible list, keeping the rest of that list as the queue.</summary>
    public async Task PlayTrackListAsync(IReadOnlyList<Track> tracks, int index = 0)
    {
        if (tracks == null || tracks.Count == 0) return;
        var selected = tracks[Math.Clamp(index, 0, tracks.Count - 1)];

        if (_demoMode)
        {
            await PlayDemoTrackAsync(selected);
            return;
        }

        var playable = tracks.Where(t => !string.IsNullOrWhiteSpace(t.Uri)).ToList();
        if (playable.Count == 0) return;
        var offset = playable.FindIndex(t => ReferenceEquals(t, selected) ||
                    (!string.IsNullOrEmpty(selected.Id) && t.Id == selected.Id && t.Uri == selected.Uri));
        if (offset < 0) offset = 0;

        // One play request takes at most 100 URIs. Start the window at the chosen song and keep
        // the rest of the list; AdvanceWindowAsync starts the next 100 songs when this window ends.
        var uris = playable.Skip(offset).Take(100).Select(t => t.Uri).ToList();

        await StartOnEngineAsync(
            id => _api.PlayAsync(uris: uris, offset: 0, deviceId: id, ct: _cts.Token),
            "Could not play that track.");

        if (!_auth.IsAuthenticated || uris.Count == 0)
        {
            ClearWindowContinuation();
            return;
        }
        lock (_windowGate)
        {
            _windowRemaining = playable.Skip(offset + uris.Count).Select(t => t.Uri).ToList();
            _windowLastUri = uris[^1];
            _windowAdvancing = false;
        }
    }

    /// <summary>Starts a Spotify context such as a playlist, album or artist.</summary>
    public async Task PlayContextAsync(string contextUri, int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(contextUri) || _demoMode) return;
        ClearWindowContinuation();

        await StartOnEngineAsync(
            id => _api.PlayAsync(contextUri: contextUri, offset: offset > 0 ? offset : null, deviceId: id, ct: _cts.Token),
            "Could not start playback.");
    }

    private bool TryBeginWindowAdvance(NowPlaying now, bool fromSkip = false)
    {
        lock (_windowGate)
        {
            if (_windowAdvancing || _windowRemaining.Count == 0 || string.IsNullOrEmpty(_windowLastUri)) return false;
            if (!now.HasTrack || !string.Equals(now.TrackUri, _windowLastUri, StringComparison.Ordinal)) return false;
            if (!fromSkip)
            {
                if (!now.IsPlaying || now.Repeat == RepeatMode.Track || now.DurationMs <= 0) return false;
                if (now.ProgressMs < now.DurationMs - 4500) return false;
            }
            _windowAdvancing = true;
            return true;
        }
    }

    private void ClearWindowContinuation()
    {
        lock (_windowGate)
        {
            _windowRemaining = new List<string>();
            _windowLastUri = "";
            _windowAdvancing = false;
        }
    }

    /// <summary>Plays the next 100 songs of a long list when the current window is used up.</summary>
    private async Task AdvanceWindowAsync()
    {
        List<string> next;
        lock (_windowGate)
        {
            next = _windowRemaining.Take(100).ToList();
            if (next.Count == 0)
            {
                _windowAdvancing = false;
                return;
            }
        }

        try
        {
            var id = await EnsureEngineForPlaybackAsync(true, _cts.Token).ConfigureAwait(false);
            if (id == null)
            {
                ClearWindowContinuation();
                return;
            }
            await _api.PlayAsync(uris: next, offset: 0, deviceId: id, ct: _cts.Token).ConfigureAwait(false);
            lock (_windowGate)
            {
                _windowRemaining = _windowRemaining.Skip(next.Count).ToList();
                _windowLastUri = next[^1];
                _windowAdvancing = false;
            }
            _useExternalDevice = false;
            _externalDeviceId = null;
            ScheduleRefresh(450);
        }
        catch (OperationCanceledException)
        {
            lock (_windowGate) _windowAdvancing = false;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not continue with the next songs of the list", ex);
            ClearWindowContinuation();
        }
    }

    private void ReportCommandError(Exception ex, string fallback)
    {
        string message;
        if (ex is SpotifyApiException apiEx && !string.IsNullOrWhiteSpace(apiEx.FriendlyMessage))
            message = apiEx.FriendlyMessage;
        else if (ex is SpotifyApiException { IsNoActiveDevice: true })
            message = "Goatify's player is not connected to Spotify right now. Wait a moment and try again.";
        else if (ex is SpotifyApiException { IsPremiumRequired: true })
            message = "In-app playback needs an active Spotify Premium account.";
        else
            message = fallback;

        Log.Warn($"{fallback} {ex.Message}", ex);
        Notify(message);
    }

    private void Notify(string message)
    {
        RunOnUi(() => UserMessage?.Invoke(this, message));
    }

    // ---------------------------------------------------------------------
    // Demo mode (no account, no engine)
    // ---------------------------------------------------------------------

    private async Task SetupDemoAsync()
    {
        _demoIndex = 0;
        _demoState = DemoData.CreateNowPlaying();
        _demoState.AlbumArt = await _artwork.GetAsync(_demoState.AlbumArtUrl, 512);
        Apply(_demoState, "spotify");
    }

    /// <summary>Starts a specific track immediately while in demo mode.</summary>
    public async Task PlayDemoTrackAsync(Track track)
    {
        if (!_demoMode || track == null) return;
        var found = -1;
        for (var i = 0; i < DemoData.Tracks.Count; i++)
        {
            var t = DemoData.Tracks[i];
            if ((!string.IsNullOrEmpty(track.Id) && t.Id == track.Id) ||
                (!string.IsNullOrEmpty(track.Uri) && t.Uri == track.Uri))
            {
                found = i;
                break;
            }
        }
        if (found >= 0) _demoIndex = found;

        _demoState = new NowPlaying
        {
            HasTrack = true,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            AlbumArtUrl = track.AlbumArtUrl,
            TrackId = track.Id,
            TrackUri = track.Uri,
            DurationMs = track.DurationMs > 0 ? track.DurationMs : 210000,
            ProgressMs = 0,
            IsPlaying = true,
            Shuffle = _demoState.Shuffle,
            Repeat = _demoState.Repeat,
            VolumePercent = _demoState.VolumePercent ?? 72,
            IsSaved = found >= 0 && found % 2 == 0
        };
        _demoState.AlbumArt = await _artwork.GetAsync(track.AlbumArtUrl, 512);
        Apply(_demoState, "spotify");
    }

    private void DemoPlayPause()
    {
        if (!_demoState.HasTrack) return;
        var playing = !_demoState.IsPlaying;
        _demoState.IsPlaying = playing;
        RunOnUi(() => _player.UpdatePlaying(playing));
    }

    private async Task DemoSkipAsync(int direction)
    {
        var count = DemoData.Tracks.Count;
        _demoIndex = ((_demoIndex + direction) % count + count) % count;
        var track = DemoData.Tracks[_demoIndex];
        var keepPlaying = _demoState.IsPlaying;
        _demoState = new NowPlaying
        {
            HasTrack = true,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            AlbumArtUrl = track.AlbumArtUrl,
            TrackId = track.Id,
            TrackUri = track.Uri,
            DurationMs = track.DurationMs,
            ProgressMs = 0,
            IsPlaying = keepPlaying,
            Shuffle = _demoState.Shuffle,
            Repeat = _demoState.Repeat,
            VolumePercent = _demoState.VolumePercent,
            IsSaved = _demoIndex % 2 == 0
        };
        _demoState.AlbumArt = await _artwork.GetAsync(track.AlbumArtUrl, 512);
        Apply(_demoState, "spotify");
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _auth.AuthStateChanged -= OnAuthStateChanged;
        _desktop.StateChanged -= OnDesktopStateChanged;
        _engine.StatusChanged -= OnEngineStatusChanged;
        _cts.Dispose();
        _desktopInitGate.Dispose();
    }
}
