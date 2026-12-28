using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Goatify.Models;
using Goatify.Services;
using Goatify.Services.Platform;

namespace Goatify.Views.Widgets;

/// <summary>
/// Shared borderless, non-activating window that hosts one widget view and handles
/// dragging, position saving, hover options and the right-click menu.
/// </summary>
public sealed class WidgetHostWindow : Window
{
    public const double PillWidth = 336;      // 304 x 56 card + 16 shadow margin on each side
    public const double PillHeight = 88;
    public const double BarWidth = 480;       // 448 x 92 card + 16 margin
    public const double BarHeight = 124;
    public const double CardWidth = 344;      // 312 x 448 card + 16 margin
    public const double CardHeight = 480;

    private readonly PlayerState _player;
    private readonly PlaybackService _playback;
    private readonly SettingsService _settings;
    private readonly IWidgetView _view;

    private bool _locked;
    private bool _pressActive;
    private bool _isDragging;
    private double _dragStartLeft;
    private double _dragStartTop;
    private Point _dragStartCursorPx;

    public WidgetHostWindow(WidgetKind kind, PlayerState player, PlaybackService playback, SettingsService settings)
    {
        Kind = kind;
        _player = player;
        _playback = playback;
        _settings = settings;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Topmost = settings.Settings.WidgetsTopmost;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        switch (kind)
        {
            case WidgetKind.Pill:
                Width = PillWidth;
                Height = PillHeight;
                _view = new PillWidgetView(player, playback);
                break;
            case WidgetKind.CompactBar:
                Width = BarWidth;
                Height = BarHeight;
                _view = new CompactBarWidgetView(player, playback);
                break;
            default:
                Width = CardWidth;
                Height = CardHeight;
                _view = new AlbumCardWidgetView(player, playback);
                break;
        }

        Content = _view;

        _view.LockToggleRequested += (_, _) => LockRequested?.Invoke(this, EventArgs.Empty);
        _view.HideRequested += (_, _) => HideRequested?.Invoke(this, EventArgs.Empty);

        SourceInitialized += OnSourceInitialized;
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        LostMouseCapture += OnLostMouseCapture;
        MouseRightButtonUp += OnMouseRightButtonUp;

        ApplyOptions(
            settings.Settings.WidgetsLocked,
            settings.Settings.ShowWidgetProgress,
            settings.Settings.ReduceEffects,
            settings.Settings.WidgetsTopmost);
    }

    public WidgetKind Kind { get; }

    public event EventHandler? OpenMainRequested;
    public event EventHandler? LockRequested;
    public event EventHandler? HideRequested;

    public void ApplyOptions(bool locked, bool showProgress, bool reduceEffects, bool topmost)
    {
        _locked = locked;
        if (_isDragging && locked)
        {
            EndDrag(save: false);
        }

        _view.SetOptions(locked, showProgress, reduceEffects);

        if (Topmost != topmost)
        {
            Topmost = topmost;
        }

        if (new WindowInteropHelper(this).Handle != IntPtr.Zero)
        {
            try { WindowEffects.SetTopmost(this, topmost); } catch { /* platform helper is optional */ }
            WidgetNative.SetTopmostNoActivate(this, topmost);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        WindowEffects.MakeWidgetWindow(this);
        WidgetNative.MakeNonActivating(this);
        WidgetNative.SetTopmostNoActivate(this, Topmost);
    }

    // -----------------------------------------------------------------
    // Drag to move without activating the window
    // -----------------------------------------------------------------

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_locked) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

        if (e.ClickCount == 2)
        {
            OpenMainRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) return;

        _pressActive = true;
        _isDragging = false;
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _dragStartCursorPx = WidgetNative.GetCursorScreenPixels();
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressActive || _locked) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(save: _isDragging);
            return;
        }

        var cursor = WidgetNative.GetCursorScreenPixels();
        var dpi = VisualTreeHelper.GetDpi(this);
        var dx = (cursor.X - _dragStartCursorPx.X) / dpi.DpiScaleX;
        var dy = (cursor.Y - _dragStartCursorPx.Y) / dpi.DpiScaleY;

        if (!_isDragging)
        {
            if (Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
            _isDragging = true;
            if (!IsMouseCaptured)
            {
                try { CaptureMouse(); } catch { /* capture is best effort */ }
            }
        }

        var (left, top) = WidgetNative.ClampToVirtualScreen(_dragStartLeft + dx, _dragStartTop + dy, Width, Height);
        Left = left;
        Top = top;
        e.Handled = true;
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressActive) return;
        var wasDragging = _isDragging;
        EndDrag(save: wasDragging);
        if (wasDragging) e.Handled = true;
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging || _pressActive)
        {
            var wasDragging = _isDragging;
            _isDragging = false;
            _pressActive = false;
            if (wasDragging) SavePosition();
        }
    }

    private void EndDrag(bool save)
    {
        var wasDragging = _isDragging;
        _isDragging = false;
        _pressActive = false;

        if (IsMouseCaptured)
        {
            try { ReleaseMouseCapture(); } catch { /* ignore */ }
        }

        if (save && wasDragging) SavePosition();
    }

    private void SavePosition()
    {
        var left = Math.Round(Left);
        var top = Math.Round(Top);
        var key = Kind.ToString();
        if (_settings.Settings.WidgetPositions.TryGetValue(key, out var existing) &&
            Math.Abs(existing.Left - left) < 0.5 && Math.Abs(existing.Top - top) < 0.5)
        {
            return;
        }

        _settings.Update(s =>
        {
            s.WidgetPositions ??= new Dictionary<string, WidgetPosition>();
            s.WidgetPositions[key] = new WidgetPosition { Left = left, Top = top };
        });
    }

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        var current = source;
        while (current != null)
        {
            if (current is ButtonBase or Thumb or Slider) return true;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    // -----------------------------------------------------------------
    // Right-click menu
    // -----------------------------------------------------------------

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try
        {
            var menu = BuildContextMenu();
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        }
        catch
        {
            // A failed menu must never take the widget down.
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = this,
            Placement = PlacementMode.MousePoint,
            StaysOpen = false
        };

        try
        {
            var styles = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Goatify;component/Views/Widgets/WidgetStyles.xaml", UriKind.Absolute)
            };
            menu.Resources.MergedDictionaries.Add(styles);
            if (styles["WidgetContextMenuStyle"] is Style menuStyle) menu.Style = menuStyle;
        }
        catch
        {
            // Fall back to the default menu look if resources are unavailable.
        }

        var settings = _settings.Settings;

        menu.Items.Add(MakeItem("Open Goatify", () => OpenMainRequested?.Invoke(this, EventArgs.Empty)));

        if (_player.HasTrack)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeItem(_player.IsPlaying ? "Pause" : "Play", () => _ = _playback.PlayPauseAsync()));
            menu.Items.Add(MakeItem("Next track", () => _ = _playback.NextAsync()));
            menu.Items.Add(MakeItem("Previous track", () => _ = _playback.PreviousAsync()));
            if (_player.CanLike)
            {
                var likeHeader = _player.IsSaved ? "Remove from Liked Songs" : "Save to Liked Songs";
                menu.Items.Add(MakeItem(likeHeader, () => _ = _playback.ToggleSavedAsync()));
            }
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Lock widgets", () => LockRequested?.Invoke(this, EventArgs.Empty), isChecked: settings.WidgetsLocked));
        menu.Items.Add(MakeItem("Hide this widget", () => HideRequested?.Invoke(this, EventArgs.Empty), enabled: !settings.WidgetsLocked));

        return menu;
    }

    private static MenuItem MakeItem(string header, Action onClick, bool isChecked = false, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = header,
            IsChecked = isChecked,
            IsEnabled = enabled
        };
        item.Click += (_, _) => onClick();
        return item;
    }
}
