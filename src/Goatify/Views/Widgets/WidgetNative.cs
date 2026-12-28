using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Goatify.Views.Widgets;

/// <summary>
/// Small Win32 helpers owned by the widget layer. They make sure widgets never take
/// focus from the app or game the user is working in, even if the platform helper
/// is unavailable.
/// </summary>
internal static class WidgetNative
{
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

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point32 point);

    [DllImport("user32.dll", EntryPoint = "GetDoubleClickTime")]
    private static extern uint GetDoubleClickTimeNative();

    /// <summary>Double-click interval in milliseconds from the user's Windows settings.</summary>
    public static uint GetDoubleClickTime()
    {
        try { return GetDoubleClickTimeNative(); } catch { return 500; }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>Returns the cursor position in physical screen pixels.</summary>
    public static Point GetCursorScreenPixels()
    {
        return GetCursorPos(out var p) ? new Point(p.X, p.Y) : new Point(0, 0);
    }

    /// <summary>Adds WS_EX_TOOLWINDOW and WS_EX_NOACTIVATE so mouse input never activates the window.</summary>
    public static void MakeNonActivating(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        try
        {
            var style = GetWindowLongPtr64(handle, GwlExStyle).ToInt64();
            style |= WsExToolWindow | WsExNoActivate;
            SetWindowLongPtr64(handle, GwlExStyle, new IntPtr(style));
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch
        {
            // Styling is an enhancement; the widget still works without it.
        }
    }

    /// <summary>Sets topmost without activating the widget.</summary>
    public static void SetTopmostNoActivate(Window window, bool topmost)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        try
        {
            SetWindowPos(handle, topmost ? HwndTopmost : HwndNotTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch
        {
            // Ignore native failures.
        }
    }

    /// <summary>Keeps a usable strip of the widget on the virtual desktop.</summary>
    public static (double Left, double Top) ClampToVirtualScreen(double left, double top, double width, double height)
    {
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vWidth = SystemParameters.VirtualScreenWidth;
        var vHeight = SystemParameters.VirtualScreenHeight;

        const double keepVisibleX = 90;
        const double keepVisibleY = 56;
        var minLeft = vLeft - width + keepVisibleX;
        var maxLeft = vLeft + vWidth - keepVisibleX;
        var minTop = vTop;
        var maxTop = vTop + vHeight - keepVisibleY;
        if (maxLeft < minLeft) maxLeft = minLeft;
        if (maxTop < minTop) maxTop = minTop;

        if (double.IsNaN(left) || double.IsInfinity(left)) left = minLeft;
        if (double.IsNaN(top) || double.IsInfinity(top)) top = minTop;
        return (Math.Clamp(left, minLeft, maxLeft), Math.Clamp(top, minTop, maxTop));
    }
}
