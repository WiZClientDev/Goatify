using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Goatify.Infrastructure;

namespace Goatify.Services;

/// <summary>
/// Downloads album art, keeps a small LRU memory cache, and stores originals on disk.
/// Supports https URLs, local files and "asset:Assets/..." pack resources (demo mode).
/// </summary>
public sealed class ArtworkService : IDisposable
{
    private const int MaxMemoryEntries = 48;
    private const long MaxMemoryBytes = 24L * 1024 * 1024;
    private const int MaxDiskEntries = 240;

    private readonly HttpClient _http;
    private readonly string _cacheDirectory;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _memory = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly SemaphoreSlim _downloadGate = new(4, 4);
    private long _memoryBytes;

    private sealed record CacheEntry(string Key, ImageSource Image, long Bytes);

    public ArtworkService(SettingsService settings)
    {
        _cacheDirectory = settings.ArtworkCacheDirectory;
        Directory.CreateDirectory(_cacheDirectory);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Goatify/1.0 (Windows desktop companion)");
        CleanupDiskCache();
    }

    public async Task<ImageSource?> GetAsync(string? source, int decodeWidth = 256, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        source = source.Trim();
        decodeWidth = Math.Clamp(decodeWidth, 32, 1024);
        var key = $"{decodeWidth}|{source}";

        lock (_gate)
        {
            if (_memory.TryGetValue(key, out var node))
            {
                if (node != _lru.First) { _lru.Remove(node); _lru.AddFirst(node); }
                return node.Value.Image;
            }
        }

        byte[]? bytes = null;
        try
        {
            if (source.StartsWith("asset:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = ReadPackResource(source["asset:".Length..].TrimStart('/'));
            }
            else if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
                     (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                bytes = await DownloadCachedAsync(uri, ct).ConfigureAwait(false);
            }
            else if (File.Exists(source))
            {
                bytes = await File.ReadAllBytesAsync(source, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Artwork failed: {source}", ex);
            return null;
        }

        if (bytes == null || bytes.Length == 0) return null;
        var image = Decode(bytes, decodeWidth);
        if (image == null) return null;

        // Track the decoded pixel size so a few large covers cannot hold tens of megabytes.
        var imageBytes = image is BitmapSource bitmapSource
            ? (long)bitmapSource.PixelWidth * bitmapSource.PixelHeight * 4
            : decodeWidth * (long)decodeWidth * 4;

        lock (_gate)
        {
            if (_memory.TryGetValue(key, out var existing))
            {
                return existing.Value.Image;
            }
            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, image, imageBytes));
            _lru.AddFirst(node);
            _memory[key] = node;
            _memoryBytes += imageBytes;
            while (_lru.Last != null &&
                   (_lru.Count > MaxMemoryEntries || _memoryBytes > MaxMemoryBytes))
            {
                var last = _lru.Last;
                _lru.RemoveLast();
                _memory.Remove(last.Value.Key);
                _memoryBytes -= last.Value.Bytes;
            }
        }
        return image;
    }

    /// <summary>Decodes image bytes (for example an SMTC thumbnail) without caching them by URL.</summary>
    public ImageSource? FromBytes(byte[]? bytes, int decodeWidth = 512)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            return Decode(bytes, Math.Clamp(decodeWidth, 32, 1024));
        }
        catch (Exception ex)
        {
            Log.Warn("Thumbnail decode failed", ex);
            return null;
        }
    }

    public void ClearMemoryCache()
    {
        lock (_gate)
        {
            _memory.Clear();
            _lru.Clear();
            _memoryBytes = 0;
        }
    }

    private static byte[]? ReadPackResource(string relativePath)
    {
        var uri = new Uri("pack://application:,,,/" + relativePath, UriKind.Absolute);
        var streamInfo = Application.GetResourceStream(uri);
        if (streamInfo?.Stream == null) return null;
        using var stream = streamInfo.Stream;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private async Task<byte[]?> DownloadCachedAsync(Uri uri, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).ToLowerInvariant();
        var path = Path.Combine(_cacheDirectory, hash + ".img");
        if (File.Exists(path))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                if (cached.Length > 0)
                {
                    try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
                    return cached;
                }
            }
            catch
            {
                // Fall through to a fresh download.
            }
        }

        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                var raced = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                if (raced.Length > 0) return raced;
            }

            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;

            try
            {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
                File.Move(temp, path, true);
            }
            catch
            {
                // A cache write failure must not prevent display.
            }
            return bytes;
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private static BitmapImage? Decode(byte[] bytes, int decodeWidth)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void CleanupDiskCache()
    {
        try
        {
            var files = new DirectoryInfo(_cacheDirectory).GetFiles("*.img");
            if (files.Length <= MaxDiskEntries) return;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxDiskEntries + 30))
            {
                try { file.Delete(); } catch { }
            }
        }
        catch
        {
            // Cache cleanup is best effort.
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _downloadGate.Dispose();
    }
}
