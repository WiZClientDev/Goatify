using System.IO;
using System.Runtime.InteropServices;
using Goatify.Infrastructure;

namespace Goatify.Services.Playback;

/// <summary>
/// Plays the raw S16LE stereo PCM stream from the embedded librespot engine through the
/// Windows default audio device using winmm waveOut. The engine's own soft mixer handles
/// volume, so this class only needs to keep a few small buffers queued.
/// </summary>
public sealed class PcmAudioOutput : IDisposable
{
    private const int WaveMapper = -1;
    private const uint CallbackNull = 0x00000000;
    private const uint WhdrDone = 0x00000001;
    private const uint WhdrPrepared = 0x00000002;

    private const int SampleRate = 44100;
    private const int Channels = 2;
    private const int BitsPerSample = 16;
    private const int BufferCount = 5;
    private const int BufferMilliseconds = 50;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern int waveOutOpen(out IntPtr hwo, IntPtr uDeviceID, ref WaveFormatEx lpFormat,
        IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);

    private readonly object _gate = new();
    private readonly int _bufferSize = (SampleRate * Channels * (BitsPerSample / 8) / 1000) * BufferMilliseconds;
    private readonly int _headerSize = Marshal.SizeOf<WaveHdr>();

    private IntPtr _device;
    private IntPtr[]? _dataPtrs;
    private IntPtr[]? _headerPtrs;
    private bool[]? _inUse;
    private byte[]? _scratch;
    private Thread? _thread;
    private volatile bool _stop;
    private int _cleanedUp;
    private string? _lastError;

    public bool IsRunning => _thread is { IsAlive: true } && !_stop;
    public string? LastError => _lastError;

    /// <summary>Opens the default audio device and starts playing bytes read from <paramref name="pcm"/>.</summary>
    public bool Start(Stream pcm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        lock (_gate)
        {
            if (_thread is { IsAlive: true } && !_stop) return true;
            _stop = false;
            Interlocked.Exchange(ref _cleanedUp, 0);
            if (!OpenDevice()) return false;

            _inUse = new bool[BufferCount];
            _scratch = new byte[_bufferSize];

            _thread = new Thread(() => Pump(pcm, ct))
            {
                IsBackground = true,
                Name = "Goatify PCM Audio"
            };
            _thread.Start();
            return true;
        }
    }

    /// <summary>Stops playback immediately and closes the device. Safe to call more than once.</summary>
    public void Stop()
    {
        _stop = true;
        var device = _device;
        if (device != IntPtr.Zero)
        {
            try { waveOutReset(device); } catch { /* Device may already be closed. */ }
        }

        Thread? thread;
        lock (_gate) thread = _thread;
        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            // The pump exits as soon as the engine's stdout closes. Do not block the caller.
            thread.Join(300);
        }
    }

    private bool OpenDevice()
    {
        try
        {
            var format = new WaveFormatEx
            {
                wFormatTag = 1, // PCM
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = SampleRate * Channels * (BitsPerSample / 8),
                nBlockAlign = Channels * (BitsPerSample / 8),
                wBitsPerSample = BitsPerSample,
                cbSize = 0
            };

            var result = waveOutOpen(out _device, new IntPtr(WaveMapper), ref format, IntPtr.Zero, IntPtr.Zero, CallbackNull);
            if (result != 0 || _device == IntPtr.Zero)
            {
                _lastError = $"Could not open the default audio device (waveOut error {result}).";
                Log.Warn($"PCM audio output: {_lastError}");
                _device = IntPtr.Zero;
                return false;
            }

            _dataPtrs = new IntPtr[BufferCount];
            _headerPtrs = new IntPtr[BufferCount];
            for (var i = 0; i < BufferCount; i++)
            {
                var data = Marshal.AllocHGlobal(_bufferSize);
                var header = Marshal.AllocHGlobal(_headerSize);
                _dataPtrs[i] = data;
                _headerPtrs[i] = header;

                var hdr = new WaveHdr
                {
                    lpData = data,
                    dwBufferLength = (uint)_bufferSize,
                    dwFlags = 0
                };
                Marshal.StructureToPtr(hdr, header, false);
                var prep = waveOutPrepareHeader(_device, header, (uint)_headerSize);
                if (prep != 0)
                {
                    _lastError = $"Could not prepare an audio buffer (waveOut error {prep}).";
                    Log.Warn($"PCM audio output: {_lastError}");
                    Cleanup();
                    return false;
                }
            }

            _lastError = null;
            return true;
        }
        catch (Exception ex)
        {
            _lastError = "Could not start audio output: " + ex.Message;
            Log.Warn("PCM audio output failed to open", ex);
            Cleanup();
            return false;
        }
    }

    private void Pump(Stream pcm, CancellationToken ct)
    {
        try
        {
            var next = 0;
            var draining = false;

            while (!_stop && !ct.IsCancellationRequested)
            {
                var slot = FindFreeSlot(ref next);
                if (slot < 0)
                {
                    Thread.Sleep(4);
                    continue;
                }

                var read = ReadFully(pcm, _scratch!, ct);
                if (read <= 0)
                {
                    // End of stream or cancellation. Let queued audio finish when it was a clean EOF.
                    draining = !_stop && !ct.IsCancellationRequested;
                    break;
                }

                var data = _dataPtrs![slot];
                var header = _headerPtrs![slot];
                if (read < _bufferSize)
                {
                    Array.Clear(_scratch!, read, _bufferSize - read);
                }
                Marshal.Copy(_scratch!, 0, data, read);

                var hdr = Marshal.PtrToStructure<WaveHdr>(header);
                hdr.lpData = data;
                hdr.dwBufferLength = (uint)read;
                hdr.dwFlags = WhdrPrepared;
                Marshal.StructureToPtr(hdr, header, false);

                var result = waveOutWrite(_device, header, (uint)_headerSize);
                if (result != 0)
                {
                    _lastError = $"Audio output stopped (waveOut error {result}).";
                    Log.Warn($"PCM audio output: {_lastError}");
                    break;
                }
                _inUse![slot] = true;

                if (read < _bufferSize)
                {
                    draining = true;
                    break;
                }
            }

            if (draining)
            {
                // Wait briefly for the last few buffers to finish, unless asked to stop.
                var deadline = Environment.TickCount64 + 600;
                while (!_stop && !ct.IsCancellationRequested && AnyInUse() && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(10);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log.Warn("PCM audio pump stopped", ex);
        }
        finally
        {
            Cleanup();
        }
    }

    private int FindFreeSlot(ref int next)
    {
        for (var offset = 0; offset < BufferCount; offset++)
        {
            var index = (next + offset) % BufferCount;
            if (!_inUse![index])
            {
                next = (index + 1) % BufferCount;
                return index;
            }

            var hdr = Marshal.PtrToStructure<WaveHdr>(_headerPtrs![index]);
            if ((hdr.dwFlags & WhdrDone) != 0)
            {
                _inUse[index] = false;
                next = (index + 1) % BufferCount;
                return index;
            }
        }
        return -1;
    }

    private bool AnyInUse()
    {
        var inUse = _inUse;
        var headers = _headerPtrs;
        if (inUse == null || headers == null) return false;
        for (var i = 0; i < BufferCount; i++)
        {
            if (!inUse[i]) continue;
            var hdr = Marshal.PtrToStructure<WaveHdr>(headers[i]);
            if ((hdr.dwFlags & WhdrDone) == 0) return true;
            inUse[i] = false;
        }
        return false;
    }

    private int ReadFully(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            if (_stop || ct.IsCancellationRequested) return 0;
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    private void Cleanup()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0) return;
        lock (_gate)
        {
            var device = _device;
            _device = IntPtr.Zero;
            var headers = _headerPtrs;
            var data = _dataPtrs;
            _headerPtrs = null;
            _dataPtrs = null;
            _inUse = null;

            if (device != IntPtr.Zero)
            {
                try { waveOutReset(device); } catch { }
                if (headers != null)
                {
                    foreach (var header in headers)
                    {
                        if (header == IntPtr.Zero) continue;
                        try { waveOutUnprepareHeader(device, header, (uint)_headerSize); } catch { }
                    }
                }
                try { waveOutClose(device); } catch { }
            }

            if (headers != null)
            {
                foreach (var header in headers)
                {
                    if (header != IntPtr.Zero) Marshal.FreeHGlobal(header);
                }
            }
            if (data != null)
            {
                foreach (var ptr in data)
                {
                    if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
                }
            }
        }
    }

    public void Dispose()
    {
        Stop();
        // If the pump is still blocked in a read, it owns the cleanup and will free
        // resources as soon as the engine's stdout closes.
        var thread = _thread;
        if (thread == null || !thread.IsAlive || thread == Thread.CurrentThread)
        {
            Cleanup();
        }
        _thread = null;
    }
}
