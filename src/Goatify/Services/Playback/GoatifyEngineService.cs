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
    private readonly SettingsService _settings;
    private readonly SpotifyAuthService _auth;
    private readonly SpotifyApiClient _api;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _deviceGate = new(1, 1);
    private readonly object _sync = new();

    private Process? _process;
    private PcmAudioOutput? _audio;
    private CancellationTokenSource? _runCts;
    private Task? _stderrTask;
    private bool _disposed;
    private string? _runningDeviceName;

    public GoatifyEngineService(SettingsService settings, SpotifyAuthService auth, SpotifyApiClient api)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _api = api ?? throw new ArgumentNullException(nameof(api));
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

    /// <summary>Starts the engine when a Spotify account is signed in. Returns true when the process is running.</summary>
    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;
            if (IsRunning)
            {
                if (string.Equals(_runningDeviceName, DeviceName, StringComparison.Ordinal)) return true;
                await StopCoreAsync().ConfigureAwait(false);
            }

            LastStartFailed = false;
            LastError = null;

            if (!_auth.IsAuthenticated)
            {
                LastError = "Sign in with Spotify to start the Goatify engine.";
                SetStatus("Engine stopped", LastError);
                return false;
            }

            if (!File.Exists(EnginePath))
            {
                LastStartFailed = true;
                LastError = "The Goatify audio engine was not found. Reinstall the app.";
                SetStatus("Engine missing", LastError);
                Log.Error($"Engine binary not found at {EnginePath}");
                return false;
            }

            Directory.CreateDirectory(CacheDirectory);
            var hasCache = HasCachedCredentials;
            string? accessToken = null;
            if (!hasCache)
            {
                try
                {
                    accessToken = await _auth.GetAccessTokenAsync(false, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warn("Could not get a Spotify token for the engine", ex);
                }
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    LastStartFailed = true;
                    LastError = "Spotify sign-in is needed before the engine can connect.";
                    SetStatus("Sign in to play", LastError);
                    return false;
                }
            }

            var deviceName = DeviceName;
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

            Process process;
            try
            {
                process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                process.Exited += OnProcessExited;
                if (!process.Start())
                {
                    LastStartFailed = true;
                    LastError = "The Goatify engine did not start.";
                    SetStatus("Engine error", LastError);
                    process.Dispose();
                    return false;
                }
            }
            catch (Exception ex)
            {
                LastStartFailed = true;
                LastError = "The Goatify engine could not start: " + ex.Message;
                SetStatus("Engine error", LastError);
                Log.Error("Could not start the Goatify engine", ex);
                return false;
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
            _stderrTask = Task.Run(() => ReadEngineLogAsync(process, accessToken, runCts.Token));
            DeviceId = null;
            SetStatus("Engine starting");

            // Catch an immediate crash (expired credentials, missing token scope, etc.).
            await Task.Delay(900).ConfigureAwait(false);
            if (process.HasExited)
            {
                LastStartFailed = true;
                LastError = "The Goatify engine could not sign in to Spotify. Reconnect your account in Settings, then try again.";
                await StopCoreAsync().ConfigureAwait(false);
                SetStatus("Engine error", LastError);
                Log.Warn($"Goatify engine exited right after start with code {SafeExitCode(process)}.");
                return false;
            }

            Log.Info($"Goatify engine started (device \"{deviceName}\", {NormalizeBitrate(_settings.Settings.AudioQualityKbps)} kbps, cached login: {hasCache}).");
            return true;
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

            var wantedName = _runningDeviceName ?? DeviceName;
            var deadline = Environment.TickCount64 + (long)Math.Max(1000, timeout.TotalMilliseconds);
            var loggedWait = false;
            SetStatus("Connecting to Spotify");

            while (!_disposed && IsRunning && Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            {
                try
                {
                    var devices = await _api.GetDevicesAsync(ct).ConfigureAwait(false);
                    var match = devices.FirstOrDefault(d =>
                        !string.IsNullOrWhiteSpace(d.Id) &&
                        string.Equals((d.Name ?? "").Trim(), wantedName, StringComparison.OrdinalIgnoreCase));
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
                    // Token or account problem; polling again will not help until re-auth.
                    LastError = string.IsNullOrWhiteSpace(ex.FriendlyMessage) ? ex.Message : ex.FriendlyMessage;
                    SetStatus("Sign in to play", LastError);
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

                await Task.Delay(650, ct).ConfigureAwait(false);
            }

            if (IsRunning && !ct.IsCancellationRequested)
            {
                LastError = "The Goatify engine is still connecting. Make sure Spotify Premium is active, then try again.";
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
        }

        DeviceId = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (process != null)
        {
            process.Exited -= OnProcessExited;
            try
            {
                if (!process.HasExited)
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
        lock (_sync)
        {
            if (!ReferenceEquals(_process, process)) return;
            _process = null;
            audio = _audio;
            _audio = null;
            cts = _runCts;
            _runCts = null;
            _runningDeviceName = null;
        }

        DeviceId = null;
        try { cts?.Cancel(); } catch { }
        try { process.Exited -= OnProcessExited; } catch { }
        var code = SafeExitCode(process);
        try { process.Dispose(); } catch { }
        if (audio != null)
        {
            try { audio.Stop(); } catch { }
            try { audio.Dispose(); } catch { }
        }
        cts?.Dispose();

        if (!_disposed)
        {
            LastError = $"The Goatify engine stopped unexpectedly (code {code}).";
            SetStatus("Engine stopped", LastError);
            Log.Warn($"Goatify engine exited unexpectedly with code {code}.");
        }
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

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; } catch { return -1; }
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

    private async Task ReadEngineLogAsync(Process process, string? secret, CancellationToken ct)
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
