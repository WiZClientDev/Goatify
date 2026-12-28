using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Goatify.Services.Platform;

/// <summary>Small Win32 helpers for rounded corners, dark chrome, and desktop-widget windows.</summary>
public static class WindowEffects
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);

    /// <summary>Asks DWM for rounded corners (2 = round, 3 = small round). No-op on older Windows.</summary>
    public static void ApplyRoundedCorners(Window window, int preference = 2)
    {
        if (window == null) return;
        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(() => ApplyRoundedCorners(window, preference));
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            SetCornerPreference(handle, preference);
            return;
        }

        EventHandler? handler = null;
        handler = (_, _) =>
        {
            window.SourceInitialized -= handler;
            var hwnd = new WindowInteropHelper(window).Handle;
            SetCornerPreference(hwnd, preference);
        };
        window.SourceInitialized += handler;
    }

    /// <summary>Rounded corners and dark title-bar hints for the custom-chrome main window.</summary>
    public static void ApplyMainWindowChrome(Window window)
    {
        if (window == null) return;
        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(() => ApplyMainWindowChrome(window));
            return;
        }

        ApplyRoundedCorners(window, 2);

        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            ApplyMainChromeToHandle(handle);
            return;
        }

        EventHandler? handler = null;
        handler = (_, _) =>
        {
            window.SourceInitialized -= handler;
            var hwnd = new WindowInteropHelper(window).Handle;
            ApplyMainChromeToHandle(hwnd);
        };
        window.SourceInitialized += handler;
    }

    /// <summary>
    /// Turns a transparent WPF window into a desktop widget: no taskbar entry, no Alt+Tab entry,
    /// and no focus stealing when clicked. Safe to call before or after the handle exists.
    /// </summary>
    public static void MakeWidgetWindow(Window window)
    {
        if (window == null) return;
        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(() => MakeWidgetWindow(window));
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            ApplyWidgetStyle(handle);
            return;
        }

        EventHandler? handler = null;
        handler = (_, _) =>
        {
            window.SourceInitialized -= handler;
            var hwnd = new WindowInteropHelper(window).Handle;
            ApplyWidgetStyle(hwnd);
        };
        window.SourceInitialized += handler;
    }

    /// <summary>Keeps a widget above normal windows, or restores normal z-order.</summary>
    public static void SetTopmost(Window window, bool topmost)
    {
        if (window == null) return;
        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(() => SetTopmost(window, topmost));
            return;
        }

        if (window.Topmost != topmost) window.Topmost = topmost;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        SetWindowPos(
            handle,
            topmost ? HwndTopmost : HwndNotTopmost,
            0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private static void ApplyMainChromeToHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        SetCornerPreference(handle, 2);
        try
        {
            var enabled = 1;
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch
        {
            // Older Windows builds do not support this attribute.
        }
    }

    private static void ApplyWidgetStyle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            var style = GetWindowLongPtrCompat(handle, GwlExStyle).ToInt64();
            style |= WsExToolWindow | WsExNoActivate;
            SetWindowLongPtrCompat(handle, GwlExStyle, new IntPtr(style));
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch
        {
            // If extended styles fail, the WPF window still works as a plain topmost window.
        }
        SetCornerPreference(handle, 2);
    }

    private static void SetCornerPreference(IntPtr handle, int preference)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            var value = preference;
            _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref value, sizeof(int));
        }
        catch
        {
            // DWM corner preferences need Windows 11; ignore elsewhere.
        }
    }

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int index)
        => IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, index)
            : new IntPtr(GetWindowLong32(hWnd, index));

    private static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int index, IntPtr value)
        => IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, index, value)
            : new IntPtr(SetWindowLong32(hWnd, index, value.ToInt32()));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
