using System.Runtime.InteropServices;
using System.Windows.Interop;
using Goatify.Infrastructure;

namespace Goatify.Services.Platform;

/// <summary>
/// Global keyboard shortcuts backed by a message-only window.
/// They work even when the main window is hidden in the tray.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkSpace = 0x20;
    private const uint VkLeft = 0x25;
    private const uint VkUp = 0x26;
    private const uint VkRight = 0x27;
    private const uint VkDown = 0x28;
    private const uint VkW = 0x57;

    private const int IdPlayPause = 0x4C01;
    private const int IdNext = 0x4C02;
    private const int IdPrevious = 0x4C03;
    private const int IdVolumeUp = 0x4C04;
    private const int IdVolumeDown = 0x4C05;
    private const int IdToggleWidgets = 0x4C06;

    private static readonly (int Id, uint Modifiers, uint Key, string Name)[] Definitions =
    {
        (IdPlayPause, ModControl | ModAlt | ModNoRepeat, VkSpace, "Play/Pause"),
        (IdNext, ModControl | ModAlt | ModNoRepeat, VkRight, "Next track"),
        (IdPrevious, ModControl | ModAlt | ModNoRepeat, VkLeft, "Previous track"),
        (IdVolumeUp, ModControl | ModAlt | ModNoRepeat, VkUp, "Volume up"),
        (IdVolumeDown, ModControl | ModAlt | ModNoRepeat, VkDown, "Volume down"),
        (IdToggleWidgets, ModControl | ModAlt | ModNoRepeat, VkW, "Show/hide widgets")
    };

    private readonly HashSet<int> _registered = new();
    private HwndSource? _source;
    private bool _enabled;
    private bool _initialized;
    private bool _disposed;

    public event EventHandler? PlayPausePressed;
    public event EventHandler? NextPressed;
    public event EventHandler? PreviousPressed;
    public event EventHandler? VolumeUpPressed;
    public event EventHandler? VolumeDownPressed;
    public event EventHandler? ToggleWidgetsPressed;

    public void Initialize()
    {
        if (_disposed || _initialized) return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(Initialize);
            return;
        }

        if (_disposed || _initialized) return;

        try
        {
            var parameters = new HwndSourceParameters("GoatifyHotkeySink")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE: message-only window, never visible.
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);
            _initialized = true;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not create global hotkey sink", ex);
            _source = null;
            _initialized = false;
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => SetEnabled(enabled));
            return;
        }

        if (enabled)
        {
            if (!_initialized) Initialize();
            _enabled = true;
            RegisterAll();
        }
        else
        {
            _enabled = false;
            UnregisterAll();
        }
    }

    private void RegisterAll()
    {
        if (!_enabled || _disposed || _source == null) return;
        var handle = _source.Handle;
        if (handle == IntPtr.Zero) return;

        foreach (var def in Definitions)
        {
            if (_registered.Contains(def.Id)) continue;
            try
            {
                if (RegisterHotKey(handle, def.Id, def.Modifiers, def.Key))
                {
                    _registered.Add(def.Id);
                }
                else
                {
                    Log.Warn($"Global hotkey already in use: Ctrl+Alt+{def.Name}");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Hotkey registration failed: {def.Name}", ex);
            }
        }
    }

    private void UnregisterAll()
    {
        if (_source == null) return;
        var handle = _source.Handle;
        foreach (var id in _registered.ToList())
        {
            try
            {
                if (handle != IntPtr.Zero) UnregisterHotKey(handle, id);
            }
            catch
            {
                // Ignore unregister failures during shutdown.
            }
        }
        _registered.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey || _disposed) return IntPtr.Zero;

        handled = true;
        var id = wParam.ToInt32();
        switch (id)
        {
            case IdPlayPause: Raise(PlayPausePressed); break;
            case IdNext: Raise(NextPressed); break;
            case IdPrevious: Raise(PreviousPressed); break;
            case IdVolumeUp: Raise(VolumeUpPressed); break;
            case IdVolumeDown: Raise(VolumeDownPressed); break;
            case IdToggleWidgets: Raise(ToggleWidgetsPressed); break;
        }
        return IntPtr.Zero;
    }

    private void Raise(EventHandler? handler)
    {
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Warn("Global hotkey handler failed", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;

        try { UnregisterAll(); } catch { }
        try
        {
            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source.Dispose();
            }
        }
        catch
        {
            // Ignore message sink cleanup errors.
        }
        _source = null;
        _initialized = false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
