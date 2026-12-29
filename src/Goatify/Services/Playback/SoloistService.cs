using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Goatify.Infrastructure;

namespace Goatify.Services.Playback;

/// <summary>
/// Manages Spotify Soloist, Spotify's official headless Connect player. Soloist is not bundled
/// with Goatify: the executable is downloaded from Spotify's CDN the first time the user saves
/// a Soloist API key. The key is kept DPAPI-protected for this Windows user and is handed to
/// Soloist through its <c>setup-api-key</c> command (stdin, never the command line).
/// </summary>
public sealed class SoloistService
{
    public const string ApiKeyPageUrl = "https://developer.spotify.com/dashboard/soloist";
    private const string DownloadUrl = "https://soloist-builds.spotifycdn.com/soloist_release_windows_x86_64.zip";

    private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("Goatify.Soloist.ApiKey.v1");
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly string _root;
    private readonly string _buildDir;
    private readonly string _dataDir;
    private readonly string _cacheDir;
    private readonly string _exePath;
    private readonly string _keyPath;
    private readonly string _zipPath;

    public SoloistService(SettingsService settings)
    {
        _root = Path.Combine(settings.DataDirectory, "soloist");
        _buildDir = Path.Combine(_root, "build");
        _dataDir = Path.Combine(_root, "data");
        _cacheDir = Path.Combine(_root, "cache");
        _exePath = Path.Combine(_buildDir, "soloist.exe");
        _keyPath = Path.Combine(_root, "api.key");
        _zipPath = Path.Combine(_root, "soloist.zip");
    }

    public string BuildDirectory => _buildDir;
    public string DataDirectory => _dataDir;
    public string CacheDirectory => _cacheDir;
    public string ExePath => _exePath;

    /// <summary>True when a usable soloist.exe download is present.</summary>
    public bool IsInstalled
    {
        get
        {
            try
            {
                var info = new FileInfo(_exePath);
                return info.Exists && info.Length > 1_000_000;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>True when a Soloist API key is stored for this Windows user.</summary>
    public bool HasApiKey
    {
        get
        {
            try { return File.Exists(_keyPath); }
            catch { return false; }
        }
    }

    /// <summary>True when Goatify can start Spotify Soloist.</summary>
    public bool IsReady => IsInstalled && HasApiKey && ReadStoredKey() != null;

    /// <summary>Checks the basic shape of a pasted Soloist API key without contacting Spotify.</summary>
    public static bool LooksLikeApiKey(string? key)
    {
        var trimmed = (key ?? "").Trim();
        if (trimmed.Length is < 16 or > 512) return false;
        foreach (var c in trimmed)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        }
        return true;
    }

    /// <summary>Downloads and unpacks Spotify Soloist from Spotify's CDN when it is not installed yet.</summary>
    public async Task EnsureInstalledAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (IsInstalled) return;

        Directory.CreateDirectory(_root);
        progress?.Report("Downloading Spotify Soloist from Spotify…");
        Log.Info("Downloading Spotify Soloist from Spotify.");
        try
        {
            using (var response = await Http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(_zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, useAsync: true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }

            progress?.Report("Unpacking Spotify Soloist…");
            Directory.CreateDirectory(_buildDir);
            using (var zip = ZipFile.OpenRead(_zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    // Only keep the known top-level files. Names are reduced to a plain file name,
                    // so archive entries cannot escape the build folder.
                    var name = Path.GetFileName(entry.FullName);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!name.Equals("soloist.exe", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("THIRD_PARTY_LICENSES.txt", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("CHANGELOG.md", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var target = Path.Combine(_buildDir, name);
                    var temp = target + ".new";
                    entry.ExtractToFile(temp, overwrite: true);
                    File.Move(temp, target, overwrite: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify Soloist download failed", ex);
            throw new InvalidOperationException("Spotify Soloist could not be downloaded. Check your internet connection and try again.");
        }
        finally
        {
            try { if (File.Exists(_zipPath)) File.Delete(_zipPath); } catch { /* Best effort. */ }
        }

        if (!IsInstalled)
        {
            throw new InvalidOperationException("The Spotify Soloist download did not contain soloist.exe. Try again later.");
        }
        Log.Info("Spotify Soloist downloaded.");
    }

    /// <summary>Deletes the installed Soloist build so the next start downloads a fresh one. The stored session is kept.</summary>
    public void EvictBuild()
    {
        try
        {
            if (File.Exists(_exePath)) File.Delete(_exePath);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not remove the old Spotify Soloist build", ex);
        }
    }

    /// <summary>Installs Soloist if needed, stores the API key for this Windows user and applies it to Soloist.</summary>
    public async Task SaveApiKeyAsync(string key, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var trimmed = (key ?? "").Trim();
        if (!LooksLikeApiKey(trimmed))
        {
            throw new InvalidOperationException("Paste the Soloist API key from developer.spotify.com/dashboard/soloist.");
        }

        await EnsureInstalledAsync(progress, ct).ConfigureAwait(false);

        progress?.Report("Saving your Soloist API key…");
        Directory.CreateDirectory(_root);
        var protectedKey = ProtectedData.Protect(Encoding.UTF8.GetBytes(trimmed), KeyEntropy, DataProtectionScope.CurrentUser);
        var tempKey = _keyPath + ".tmp";
        await File.WriteAllBytesAsync(tempKey, protectedKey, ct).ConfigureAwait(false);
        File.Move(tempKey, _keyPath, overwrite: true);
        try
        {
            await RunSetupApiKeyAsync(trimmed, ct).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(_keyPath); } catch { /* Best effort. */ }
            throw;
        }
        Log.Info("Spotify Soloist API key saved.");
    }

    /// <summary>
    /// Makes sure Soloist's data folder holds the API key (it can be missing after cleaning the
    /// data folder or after the build was replaced). Re-applies the stored key when needed.
    /// </summary>
    public async Task EnsureDataKeyAsync(CancellationToken ct = default)
    {
        var stored = Path.Combine(_dataDir, "credentials", "api_key");
        if (File.Exists(stored)) return;
        var key = ReadStoredKey();
        if (key == null)
        {
            throw new InvalidOperationException("No Spotify Soloist API key is saved.");
        }
        await RunSetupApiKeyAsync(key, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the stored API key, Soloist login and cache. The downloaded player stays.</summary>
    public void SignOut()
    {
        try { if (File.Exists(_keyPath)) File.Delete(_keyPath); } catch (Exception ex) { Log.Warn("Could not remove the Spotify Soloist API key", ex); }
        foreach (var dir in new[] { _dataDir, _cacheDir })
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                    break;
                }
                catch (Exception ex) when (attempt < 2)
                {
                    _ = ex;
                    Thread.Sleep(150);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Could not remove {dir}", ex);
                }
            }
        }
    }

    private string? ReadStoredKey()
    {
        try
        {
            if (!File.Exists(_keyPath)) return null;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_keyPath), KeyEntropy, DataProtectionScope.CurrentUser);
            var key = Encoding.UTF8.GetString(bytes).Trim();
            return LooksLikeApiKey(key) ? key : null;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not read the saved Spotify Soloist API key", ex);
            return null;
        }
    }

    private async Task RunSetupApiKeyAsync(string key, CancellationToken ct)
    {
        Directory.CreateDirectory(_dataDir);
        var psi = new ProcessStartInfo
        {
            FileName = _exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _buildDir
        };
        psi.ArgumentList.Add("setup-api-key");
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(_dataDir);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Spotify Soloist did not start.");
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify Soloist setup-api-key could not start", ex);
            throw new InvalidOperationException("Spotify Soloist could not start. Try again.");
        }

        // The key goes through stdin so it never shows up in the process command line.
        try
        {
            await process.StandardInput.WriteLineAsync(key.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("Could not pass the Soloist API key to setup-api-key", ex);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* Already gone. */ }
                if (ct.IsCancellationRequested) throw;
                throw new InvalidOperationException("Spotify Soloist did not answer while saving the API key. Try again.");
            }
        }

        _ = await stdoutTask.ConfigureAwait(false);
        var detail = (await stderrTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
        {
            if (detail.Length > 300) detail = detail[..300];
            Log.Warn($"Spotify Soloist setup-api-key failed (code {process.ExitCode}): {detail}");
            throw new InvalidOperationException("Spotify Soloist did not accept the API key. Copy a fresh key from developer.spotify.com/dashboard/soloist and try again.");
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Goatify/2.1.0");
        return client;
    }
}
