using System.Diagnostics;
using System.IO;
using System.Text;
using Goatify.Infrastructure;
using Goatify.Services.Spotify;

namespace Goatify.Services.Playback;

/// <summary>
/// Owns the bundled Goatify audio engine (librespot 0.8.0, pipe PCM backend). The engine
/// connects directly to Spotify as a Connect device and streams audio to our PCM player,
/// so the Spotify desktop app does not need to be installed or running.
/// </summary>
public sealed class GoatifyEngineService : IDisposable
{
    private const int StartupProbeMs = 2200;

    private sealed record EngineSignal(bool Exited, int ExitCode, bool Rejected, string? Detail);

    private sealed record LaunchOutcome(bool Ok, bool Rejected, string? Error, int ExitCode);

    private readonly SettingsService _settings;
    private readonly SpotifyAuthService _auth;
    private readonly SpotifyApiClient _api;
    private readonly SoloistService _soloist;
    private readonly List<DateTime> _audioKeyErrors = new();
    private bool _audioKeyRefusalReported;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _deviceGate = new(1, 1);
    private readonly object _sync = new();

    private Process? _process;
    private PcmAudioOutput? _audio;
    private CancellationTokenSource? _runCts;
    private Task? _stderrTask;
    private TaskCompletionSource<EngineSignal>? _startupSignal;
    private bool _disposed;
    private string? _runningDeviceName;
    private volatile bool _logRejected;

    public GoatifyEngineService(SettingsService settings, SpotifyAuthService auth, SpotifyApiClient api, SoloistService soloist)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _soloist = soloist ?? throw new ArgumentNullException(nameof(soloist));
        EnginePath = ResolveEnginePath();
        CacheDirectory = Path.Combine(_settings.DataDirectory, "engine");
    }

    public string EnginePath { get; }
    public string CacheDirectory { get; }
    public string DeviceName => NormalizeDeviceName(_settings.Settings.EngineDeviceName);
    public string? DeviceId { get; private set; }
    public string StatusText { get; private set; } = "Engine stopped";
    public string? LastError { get; private set; }
    public bool LastStartFailed { get; private set; }

    /// <summary>True when the last device lookup could not reach Spotify (rate limit, quota or network).</summary>
    public bool DeviceLookupFailed { get; private set; }

    /// <summary>True when Spotify explicitly rejected the engine's sign-in credentials.</summary>
    public bool AuthRejected { get; private set; }

    /// <summary>True when the running player is Spotify Soloist instead of the bundled librespot engine.</summary>
    public bool UsingSoloist { get; private set; }

    /// <summary>True when Spotify refused the audio key for this account, so librespot cannot play songs.</summary>
    public bool AudioKeysRefused { get; private set; }

    public event EventHandler? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                try { return _process is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    /// <summary>True when the engine has cached reusable credentials from an earlier login.</summary>
    public bool HasCachedCredentials
    {
        get
        {
            if (_soloist.IsReady) return true;
            try { return File.Exists(Path.Combine(CacheDirectory, "credentials.json")); }
            catch { return false; }
        }
    }

    private static string ResolveEnginePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Engine", "librespot.exe"),
            Path.Combine(baseDir, "librespot.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Engine", "librespot.exe"))
        };
        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) return candidate; } catch { }
        }
        return candidates[0];
    }

    private static string NormalizeDeviceName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return "Goatify";
        return trimmed.Length > 40 ? trimmed[..40] : trimmed;
    }

    private void SetStatus(string status, string? error = null)
    {
        StatusText = status;
        if (error != null) LastError = error;
        try { StatusChanged?.Invoke(this, EventArgs.Empty); } catch (Exception ex) { Log.Warn("Engine status handler failed", ex); }
    }

    private void Fail(string error, string status)
    {
        LastStartFailed = true;
        LastError = error;
        SetStatus(status, error);
    }

    /// <summary>Starts the engine when a Spotify account is signed in. Returns true when the process is running.</summary>
    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;

            var deviceName = DeviceName;
            if (IsRunning)
            {
                if (string.Equals(_runningDeviceName, deviceName, StringComparison.Ordinal)) return true;
                await StopCoreAsync().ConfigureAwait(false);
            }

            LastStartFailed = false;
            AuthRejected = false;
            LastError = null;
            UsingSoloist = false;
            AudioKeysRefused = false;
            _audioKeyRefusalReported = false;
            lock (_audioKeyErrors) _audioKeyErrors.Clear();

            if (!_auth.IsAuthenticated)
            {
                Fail("Sign in with Spotify to start the Goatify engine.", "Engine stopped");
                return false;
            }

            // When Spotify Soloist is set up, it is the player. It uses its own Spotify session,
            // so it works even when Spotify refuses librespot's audio keys.
            if (_soloist.IsReady)
            {
                return await StartSoloistAsync(deviceName, ct).ConfigureAwait(false);
            }

            if (!File.Exists(EnginePath))
            {
                Fail("The Goatify audio engine was not found. Reinstall the app.", "Engine missing");
                Log.Error($"Engine binary not found at {EnginePath}");
                return false;
            }

            Directory.CreateDirectory(CacheDirectory);
            var hadCache = HasCachedCredentials;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var useCache = attempt == 0 && hadCache;
                string? accessToken = null;
                if (!useCache)
                {
                    try
                    {
                        accessToken = await _auth.GetPlaybackAccessTokenAsync(false, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn("Could not get a Spotify token for the engine", ex);
                    }
                    if (string.IsNullOrWhiteSpace(accessToken))
                    {
                        Fail("Spotify sign-in is needed before the engine can connect.", "Sign in to play");
                        return false;
                    }
                }

                var outcome = await LaunchAsync(deviceName, accessToken, hadCache, ct).ConfigureAwait(false);
                if (outcome.Ok) return true;

                await StopCoreAsync().ConfigureAwait(false);

                if (outcome.Rejected && attempt == 0 && hadCache)
                {
                    // Cached player credentials can go stale (password change, revoked app, account switch).
                    Log.Warn("The Goatify engine rejected its cached credentials. Clearing the cache and retrying with a fresh token.");
                    DeleteCache();
                    continue;
                }

                if (outcome.Rejected)
                {
                    DeleteCache();
                    AuthRejected = true;
                    Fail("Spotify rejected the player sign-in. Disconnect, then connect your Spotify account again in Settings.", "Engine error");
                    return false;
                }

                Fail(outcome.Error ?? "The Goatify engine stopped right after starting. Try again.", "Engine error");
                return false;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<bool> StartSoloistAsync(string deviceName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!_soloist.IsInstalled)
            {
                SetStatus("Downloading Spotify Soloist");
                try
                {
                    await _soloist.EnsureInstalledAsync(null, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Warn("Spotify Soloist download failed", ex);
                    Fail(ex.Message, "Engine error");
                    return false;
                }
            }

            try
            {
                await _soloist.EnsureDataKeyAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Log.Warn("Applying the saved Spotify Soloist API key failed", ex);
                Fail("The saved Spotify Soloist API key could not be applied. Save the key again in Settings.", "Engine error");
                return false;
            }

            var outcome = await LaunchSoloistAsync(deviceName, ct).ConfigureAwait(false);
            if (outcome.Ok)
            {
                UsingSoloist = true;
                return true;
            }

            await StopCoreAsync().ConfigureAwait(false);

            if (outcome.ExitCode == 10)
            {
                if (attempt == 0)
                {
                    // Spotify Soloist builds expire 90 days after their build date. Get a new build and retry once.
                    Log.Warn("Spotify Soloist build expired. Downloading a new build.");
                    _soloist.EvictBuild();
                    continue;
                }
                Fail("Spotify Soloist needs a newer build, but Spotify has not published one yet. Try again later.", "Engine error");
                return false;
            }

            if (outcome.Rejected)
            {
                Fail("Spotify rejected the Soloist API key. Create a new key at developer.spotify.com/dashboard/soloist and save it in Settings.", "Engine error");
                return false;
            }

            Fail(outcome.Error ?? "Spotify Soloist stopped right after starting. Try again.", "Engine error");
            return false;
        }
        return false;
    }

    private ProcessStartInfo BuildSoloistStartInfo(string deviceName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _soloist.ExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            WorkingDirectory = _soloist.BuildDirectory
        };
        psi.ArgumentList.Add("--device-name");
        psi.ArgumentList.Add(deviceName);
        psi.ArgumentList.Add("--integrator-name");
        psi.ArgumentList.Add("Goatify");
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(_soloist.DataDirectory);
        psi.ArgumentList.Add("--cache-dir");
        psi.ArgumentList.Add(_soloist.CacheDirectory);
        psi.ArgumentList.Add("--initial-volume");
        psi.ArgumentList.Add("70");
        return psi;
    }

    private async Task<LaunchOutcome> LaunchSoloistAsync(string deviceName, CancellationToken ct)
    {
        var psi = BuildSoloistStartInfo(deviceName);
        Process process;
        try
        {
            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!process.Start())
            {
                process.Dispose();
                return new LaunchOutcome(false, false, "Spotify Soloist could not start.", -1);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Spotify Soloist could not start", ex);
            return new LaunchOutcome(false, false, "Spotify Soloist could not start: " + ex.Message, -1);
        }

        var signal = new TaskCompletionSource<EngineSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCts = new CancellationTokenSource();
        lock (_sync)
        {
            _process = process;
            _audio = null;
            _runCts = runCts;
            _startupSignal = signal;
            _runningDeviceName = deviceName;
        }
        process.Exited += OnProcessExited;
        _stderrTask = Task.Run(() => ReadSoloistLogAsync(process, signal, runCts.Token));
        DeviceId = null;
        SetStatus("Engine starting");

        try
        {
            var completed = await Task.WhenAny(signal.Task, Task.Delay(StartupProbeMs, ct)).ConfigureAwait(false);
            if (completed == signal.Task)
            {
                var s = await signal.Task.ConfigureAwait(false);
                Log.Warn($"Spotify Soloist failed during startup (exited: {s.Exited}, code: {s.ExitCode}, rejected: {s.Rejected}).");
                return new LaunchOutcome(false, s.Rejected,
                    s.Rejected ? null : $"Spotify Soloist stopped during startup (code {s.ExitCode}).", s.ExitCode);
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return new LaunchOutcome(false, false, "Engine start was canceled.", -1);
        }

        lock (_sync)
        {
            if (ReferenceEquals(_startupSignal, signal)) _startupSignal = null;
        }

        Log.Info($"Goatify engine started (Spotify Soloist, device \"{deviceName}\").");
        return new LaunchOutcome(true, false, null, 0);
    }

    private async Task ReadSoloistLogAsync(Process process, TaskCompletionSource<EngineSignal>? signal, CancellationToken ct)
    {
        // Soloist messages are needed for the log, not for audio. Drain stderr so the pipe cannot fill.
        _ = Task.Run(() => DrainAsync(process.StandardError.BaseStream, ct));
        var logDir = Path.Combine(_settings.DataDirectory, "logs");
        var logPath = Path.Combine(logDir, "engine.log");
        try
        {
            Directory.CreateDirectory(logDir);
            var reader = process.StandardOutput;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                if (line.Length == 0) continue;
                var safe = line.Length > 500 ? line[..500] : line;
                if (IsSoloistRejectedLine(safe))
                {
                    _logRejected = true;
                    Log.Warn($"Spotify Soloist sign-in was rejected: {safe}");
                    signal?.TrySetResult(new EngineSignal(false, -1, true, safe));
                }
                AppendEngineLogLine(logPath, safe);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("Reading the Spotify Soloist log failed", ex);
        }
    }

    private ProcessStartInfo BuildStartInfo(string deviceName, string? accessToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = EnginePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            WorkingDirectory = Path.GetDirectoryName(EnginePath) ?? AppContext.BaseDirectory
        };
        psi.ArgumentList.Add("--name");
        psi.ArgumentList.Add(deviceName);
        psi.ArgumentList.Add("--backend");
        psi.ArgumentList.Add("pipe");
        psi.ArgumentList.Add("--format");
        psi.ArgumentList.Add("S16");
        psi.ArgumentList.Add("--bitrate");
        psi.ArgumentList.Add(NormalizeBitrate(_settings.Settings.AudioQualityKbps));
        psi.ArgumentList.Add("--device-type");
        psi.ArgumentList.Add("computer");
        psi.ArgumentList.Add("--disable-discovery");
        psi.ArgumentList.Add("--cache");
        psi.ArgumentList.Add(CacheDirectory);
        psi.ArgumentList.Add("--initial-volume");
        psi.ArgumentList.Add("70");
        psi.ArgumentList.Add("--volume-ctrl");
        psi.ArgumentList.Add("log");
        if (_settings.Settings.AudioNormalization)
        {
            psi.ArgumentList.Add("--enable-volume-normalisation");
        }
        // Keep the access token out of the command line and logs. librespot reads this env var.
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            psi.Environment["LIBRESPOT_ACCESS_TOKEN"] = accessToken;
        }
        return psi;
    }

    private async Task<LaunchOutcome> LaunchAsync(string deviceName, string? accessToken, bool usedCache, CancellationToken ct)
    {
        var psi = BuildStartInfo(deviceName, accessToken);
        var signal = new TaskCompletionSource<EngineSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        Process process;
        try
        {
            lock (_sync)
            {
                _startupSignal = signal;
                _logRejected = false;
            }
            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Exited += OnProcessExited;
            if (!process.Start())
            {
                process.Dispose();
                return new LaunchOutcome(false, false, "The Goatify engine did not start.", -1);
            }
        }
        catch (Exception ex)
        {
            lock (_sync) _startupSignal = null;
            Log.Error("Could not start the Goatify engine", ex);
            return new LaunchOutcome(false, false, "The Goatify engine could not start: " + ex.Message, -1);
        }

        var runCts = new CancellationTokenSource();
        var audio = new PcmAudioOutput();
        var stdout = process.StandardOutput.BaseStream;
        if (!audio.Start(stdout, runCts.Token))
        {
            // No audio device (for example a remote session). Drain PCM so the engine stays connected.
            Log.Warn($"Engine audio output unavailable: {audio.LastError ?? "unknown error"}");
            _ = Task.Run(() => DrainAsync(stdout, runCts.Token));
        }

        lock (_sync)
        {
            _process = process;
            _audio = audio;
            _runCts = runCts;
            _runningDeviceName = deviceName;
        }
        _stderrTask = Task.Run(() => ReadEngineLogAsync(process, accessToken, signal, runCts.Token));
        DeviceId = null;
        SetStatus("Engine starting");

        try
        {
            var completed = await Task.WhenAny(signal.Task, Task.Delay(StartupProbeMs, ct)).ConfigureAwait(false);
            if (completed == signal.Task)
            {
                var s = await signal.Task.ConfigureAwait(false);
                Log.Warn($"Goatify engine failed during startup (exited: {s.Exited}, code: {s.ExitCode}, rejected: {s.Rejected}).");
                return new LaunchOutcome(false, s.Rejected,
                    s.Rejected ? null : $"The Goatify engine stopped during startup (code {s.ExitCode}).", s.ExitCode);
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return new LaunchOutcome(false, false, "Engine start was canceled.", -1);
        }

        lock (_sync)
        {
            if (ReferenceEquals(_startupSignal, signal)) _startupSignal = null;
        }

        Log.Info($"Goatify engine started (device \"{deviceName}\", {NormalizeBitrate(_settings.Settings.AudioQualityKbps)} kbps, cached login: {usedCache}).");
        return new LaunchOutcome(true, false, null, 0);
    }

    /// <summary>Waits until the engine's Connect device shows up in the Spotify account and returns its id.</summary>
    public async Task<string?> EnsureDeviceAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed) return null;
        var existing = DeviceId;
        if (existing != null && IsRunning) return existing;
        if (!IsRunning) return null;

        await _deviceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || !IsRunning) return null;
            if (DeviceId != null) return DeviceId;
            DeviceLookupFailed = false;

            var wantedName = _runningDeviceName ?? DeviceName;
            var deadline = Environment.TickCount64 + (long)Math.Max(1000, timeout.TotalMilliseconds);
            var loggedWait = false;
            SetStatus("Connecting to Spotify");

            while (!_disposed && IsRunning && Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            {
                try
                {
                    var devices = await _api.GetDevicesAsync(ct).ConfigureAwait(false);
                    // If two PCs share a device name, prefer the one Spotify already marks as active.
                    var matches = devices.Where(d =>
                        !string.IsNullOrWhiteSpace(d.Id) &&
                        string.Equals((d.Name ?? "").Trim(), wantedName, StringComparison.OrdinalIgnoreCase)).ToList();
                    var match = matches.FirstOrDefault(d => d.IsActive) ?? matches.FirstOrDefault();
                    if (match != null)
                    {
                        DeviceId = match.Id;
                        LastStartFailed = false;
                        LastError = null;
                        SetStatus("Engine ready");
                        Log.Info($"Goatify engine device is online: {match.Name}.");
                        return match.Id;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (SpotifyApiException ex) when (ex.StatusCode is 401 or 403)
                {
                    LastError = string.IsNullOrWhiteSpace(ex.FriendlyMessage) ? ex.Message : ex.FriendlyMessage;
                    SetStatus("Sign in to play", LastError);
                    return null;
                }
                catch (SpotifyApiException ex)
                {
                    // Rate limit, quota or network trouble: stop waiting and let the caller back off.
                    // The engine stays running; it is not restarted for an API outage.
                    DeviceLookupFailed = true;
                    if (!loggedWait)
                    {
                        loggedWait = true;
                        Log.Warn($"Spotify device list is not available right now ({ex.Message}).");
                    }
                    return null;
                }
                catch (Exception ex)
                {
                    if (!loggedWait)
                    {
                        loggedWait = true;
                        Log.Warn("Waiting for the Goatify engine device failed once; will retry.", ex);
                    }
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            if (IsRunning && !ct.IsCancellationRequested)
            {
                LastError = UsingSoloist
                    ? "Spotify Soloist is running but not in your account's device list yet. Open the Spotify app once, pick this device and start a song. If you already paired it, check the Soloist API key in Settings."
                    : "The Goatify player is still connecting. Make sure Spotify Premium is active, then try again.";
                SetStatus("Engine not ready", LastError);
            }
            return DeviceId;
        }
        finally
        {
            _deviceGate.Release();
        }
    }

    /// <summary>Stops the engine, clears stale cached credentials, and signs in again with a fresh token.</summary>
    public async Task<bool> RestartWithFreshTokenAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        await StopAsync().ConfigureAwait(false);
        DeleteCache();
        return await StartAsync(ct).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        Process? process;
        PcmAudioOutput? audio;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            process = _process;
            audio = _audio;
            cts = _runCts;
            _process = null;
            _audio = null;
            _runCts = null;
            _runningDeviceName = null;
            _startupSignal = null;
        }

        DeviceId = null;
        UsingSoloist = false;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (process != null)
        {
            process.Exited -= OnProcessExited;
            try
            {
                if (!SafeHasExited(process))
                {
                    process.Kill(entireProcessTree: true);
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Stopping the Goatify engine timed out", ex);
            }
            try { process.Dispose(); } catch { }
        }

        if (audio != null)
        {
            try { audio.Stop(); } catch { }
            try { audio.Dispose(); } catch { }
        }

        cts?.Dispose();
        if (StatusText != "Engine stopped") SetStatus("Engine stopped");
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (sender is not Process process) return;
        PcmAudioOutput? audio;
        CancellationTokenSource? cts;
        TaskCompletionSource<EngineSignal>? signal;
        lock (_sync)
        {
            if (!ReferenceEquals(_process, process))
            {
                // The process exited while StartAsync still owned it: only release the waiter.
                _startupSignal?.TrySetResult(new EngineSignal(true, SafeExitCode(process), false, null));
                return;
            }
            _process = null;
            audio = _audio;
            _audio = null;
            cts = _runCts;
            _runCts = null;
            _runningDeviceName = null;
            signal = _startupSignal;
            _startupSignal = null;
        }

        DeviceId = null;
        var wasSoloist = UsingSoloist;
        UsingSoloist = false;
        var code = SafeExitCode(process);
        try { process.Exited -= OnProcessExited; } catch { }
        try { process.Dispose(); } catch { }
        try { cts?.Cancel(); } catch { }
        if (audio != null)
        {
            try { audio.Stop(); } catch { }
            try { audio.Dispose(); } catch { }
        }
        cts?.Dispose();

        if (signal != null)
        {
            // StartAsync is waiting for this and reports the failure itself.
            signal.TrySetResult(new EngineSignal(true, code, false, null));
            return;
        }

        if (!_disposed)
        {
            if (wasSoloist && code == 10)
            {
                // An expired build never runs again. Remove it so the next start downloads a fresh build.
                _soloist.EvictBuild();
                LastError = "Spotify Soloist build expired. Goatify downloads a new build when the player restarts.";
                SetStatus("Engine stopped", LastError);
                Log.Warn("Spotify Soloist build expired (code 10). A new build is downloaded on the next start.");
                return;
            }
            if (wasSoloist && _logRejected)
            {
                Fail("Spotify rejected the Soloist API key. Create a new key at developer.spotify.com/dashboard/soloist and save it in Settings.", "Engine error");
                Log.Warn($"Spotify Soloist sign-in was rejected after startup (code {code}).");
                return;
            }
            if (_logRejected)
            {
                // The engine signed in after the startup check, then Spotify rejected it.
                DeleteCache();
                AuthRejected = true;
                Fail("Spotify rejected the player sign-in. Disconnect, then connect your Spotify account again in Settings.", "Engine error");
                Log.Warn($"Goatify engine sign-in was rejected after startup (code {code}).");
                return;
            }
            LastError = $"The Goatify engine stopped unexpectedly (code {code}).";
            SetStatus("Engine stopped", LastError);
            Log.Warn($"Goatify engine exited unexpectedly with code {code}.");
        }
    }

    /// <summary>Removes the stored Spotify Soloist API key and session. Call on disconnect.</summary>
    public void ForgetSoloistLogin()
    {
        UsingSoloist = false;
        _soloist.SignOut();
    }

    /// <summary>Deletes the cached reusable credentials and audio cache. Call while the engine is stopped.</summary>
    public void DeleteCache()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(CacheDirectory)) Directory.Delete(CacheDirectory, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 2)
            {
                Thread.Sleep(150);
                _ = ex;
            }
            catch (Exception ex)
            {
                Log.Warn("Could not clear the Goatify engine cache", ex);
            }
        }
    }

    private static string NormalizeBitrate(int kbps) => kbps switch
    {
        96 => "96",
        320 => "320",
        _ => "160"
    };

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; } catch { return true; }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; } catch { return -1; }
    }

    private static bool IsSoloistRejectedLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return false;
        var lower = line.ToLowerInvariant();
        if (lower.Contains("unauthorized")) return true;
        return lower.Contains("api key") && (lower.Contains("invalid") || lower.Contains("rejected") || lower.Contains("expired"));
    }

    /// <summary>Counts audio key errors from librespot so the app can point the user to Spotify Soloist.</summary>
    private void RegisterAudioKeyRefusal()
    {
        if (AudioKeysRefused) return;
        var now = DateTime.UtcNow;
        lock (_audioKeyErrors)
        {
            _audioKeyErrors.RemoveAll(t => (now - t).TotalSeconds > 60);
            _audioKeyErrors.Add(now);
            if (_audioKeyRefusalReported || _audioKeyErrors.Count < 2) return;
            _audioKeyRefusalReported = true;
        }
        AudioKeysRefused = true;
        const string message = "Spotify refused the audio key for your account, so the built-in player cannot play songs. Set up Spotify Soloist in Settings to play with Spotify's official player.";
        LastError = message;
        SetStatus("Audio keys refused", message);
        Log.Warn("Spotify refused the engine's audio key. The built-in player cannot play songs on this account; Spotify Soloist is needed.");
    }

    private static bool IsRejectedLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return false;
        return line.Contains("could not initialize spirc", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("INVALID_CREDENTIALS", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("Login request was denied", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("BadCredentials", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DrainAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            var buffer = new byte[16 * 1024];
            while (!ct.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
            }
        }
        catch { /* Stream closed. */ }
    }

    private async Task ReadEngineLogAsync(Process process, string? secret, TaskCompletionSource<EngineSignal>? signal, CancellationToken ct)
    {
        var logDir = Path.Combine(_settings.DataDirectory, "logs");
        var logPath = Path.Combine(logDir, "engine.log");
        try
        {
            Directory.CreateDirectory(logDir);
            var reader = process.StandardError;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                if (line.Length == 0) continue;
                var safe = line.Length > 500 ? line[..500] : line;
                if (!string.IsNullOrEmpty(secret)) safe = safe.Replace(secret, "***", StringComparison.Ordinal);

                if (IsRejectedLine(safe))
                {
                    _logRejected = true;
                    Log.Warn($"Goatify engine sign-in was rejected: {safe}");
                    signal?.TrySetResult(new EngineSignal(false, -1, true, safe));
                }
                else if (safe.Contains("error audio key", StringComparison.OrdinalIgnoreCase))
                {
                    RegisterAudioKeyRefusal();
                }

                AppendEngineLogLine(logPath, safe);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("Reading the engine log failed", ex);
        }
    }

    private static void AppendEngineLogLine(string logPath, string safe)
    {
        try
        {
            var info = new FileInfo(logPath);
            if (info.Exists && info.Length > 1_000_000)
            {
                var old = logPath + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(logPath, old);
            }
            File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} {safe}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
            // Engine logging must never break audio.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warn("Engine dispose failed", ex);
        }
        _lifecycle.Dispose();
        _deviceGate.Dispose();
    }
}
