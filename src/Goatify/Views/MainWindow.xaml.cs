using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services.Platform;
using Goatify.ViewModels;

namespace Goatify.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<string, FrameworkElement> _pages = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _volumeDebounce;
    private HwndSource? _hwndSource;
    private bool _isSeeking;
    private bool _syncingVolume;

    public MainWindow()
    {
        InitializeComponent();

        // Fit the default window inside the current work area (small or scaled screens).
        var work = SystemParameters.WorkArea;
        WindowStartupLocation = WindowStartupLocation.Manual;
        MinWidth = Math.Min(1040, Math.Max(920, work.Width - 24));
        MinHeight = Math.Min(680, Math.Max(560, work.Height - 24));
        Width = Math.Min(1320, Math.Max(MinWidth, work.Width - 32));
        Height = Math.Min(840, Math.Max(MinHeight, work.Height - 32));
        Left = work.Left + Math.Max(0, (work.Width - Width) / 2);
        Top = work.Top + Math.Max(0, (work.Height - Height) / 2);

        _vm = new MainViewModel(App.Current.Services);
        DataContext = _vm;
        // The popup lives outside the visual tree, so give it the view model explicitly.
        DevicesPopup.DataContext = _vm;
        App.Current.Services.Theme.ThemeChanged += OnThemeChanged;
        App.Current.Services.Settings.Changed += OnSettingsChanged;

        SourceInitialized += (_, _) =>
        {
            try { WindowEffects.ApplyMainWindowChrome(this); }
            catch (Exception ex) { Log.Warn("Could not apply window chrome", ex); }

            var handle = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(handle);
            _hwndSource?.AddHook(WndProc);
        };
        Closed += (_, _) =>
        {
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            App.Current.Services.Theme.ThemeChanged -= OnThemeChanged;
            App.Current.Services.Settings.Changed -= OnSettingsChanged;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Player.PropertyChanged -= OnPlayerPropertyChanged;
        };
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Deactivated += (_, _) => { if (DevicesPopup != null) DevicesPopup.IsOpen = false; };
        PreviewKeyDown += OnWindowPreviewKeyDown;

        _vm.Player.PropertyChanged += OnPlayerPropertyChanged;
        _vm.PropertyChanged += OnViewModelPropertyChanged;

        _volumeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
        _volumeDebounce.Tick += OnVolumeDebounceTick;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            SyncSeekSlider();
            SyncVolumeSlider();
        };

        HookSeekSlider();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Log.Info($"Main window shown (render tier {RenderCapability.Tier >> 16}).");
        // Show the first page at once. Search, Library and Settings are built on first visit.
        EnsurePage(_vm.CurrentPage);
        try
        {
            await _vm.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Main view model initialization failed", ex);
        }

        SyncSeekSlider();
        SyncVolumeSlider();
        ApplyChromeLayout();
    }

    // ---------------------------------------------------------------------
    // Lazy pages: only the visible page exists until the user opens another
    // ---------------------------------------------------------------------

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(MainViewModel.CurrentPage))
        {
            EnsurePage(_vm.CurrentPage);
        }
    }

    private void EnsurePage(string? page)
    {
        var key = string.IsNullOrWhiteSpace(page) ? "Home" : page;

        // Only Home stays alive. Drop every other page as soon as it is no longer shown so its
        // visual tree and view model (Settings is large) do not stay in memory for the session.
        foreach (var pair in _pages.ToList())
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(pair.Key, "Home", StringComparison.OrdinalIgnoreCase)) continue;
            pair.Value.Visibility = Visibility.Collapsed;
            PageHost.Children.Remove(pair.Value);
            _pages.Remove(pair.Key);
            if (pair.Value is IDisposable disposable)
            {
                try { disposable.Dispose(); }
                catch (Exception ex) { Log.Warn($"Disposing the {pair.Key} page failed", ex); }
            }
        }

        if (!_pages.ContainsKey(key))
        {
            FrameworkElement view;
            try
            {
                view = key.ToLowerInvariant() switch
                {
                    "search" => new SearchView(),
                    "library" => new LibraryView(),
                    "settings" => new SettingsView(),
                    _ => new HomeView()
                };
            }
            catch (Exception ex)
            {
                // A broken page must never take the whole shell down.
                Log.Error($"Could not create the {key} page", ex);
                view = new TextBlock
                {
                    Text = "This page could not load. Open another page and try again.",
                    Foreground = TryFindResource("TextSecondaryBrush") as Brush,
                    Margin = new Thickness(28, 24, 28, 24),
                    TextWrapping = TextWrapping.Wrap
                };
            }
            _pages[key] = view;
            PageHost.Children.Add(view);
        }

        foreach (var pair in _pages)
        {
            pair.Value.Visibility = string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    // ---------------------------------------------------------------------
    // Customization: sidebar mode, player layout, vinyl, equalizer, grain
    // ---------------------------------------------------------------------

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyChromeLayout();

    private void OnSettingsChanged(object? sender, EventArgs e) => ApplyChromeLayout();

    private void ApplyChromeLayout()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ApplyChromeLayout);
            return;
        }

        try
        {
            var app = Application.Current;
            if (app?.Resources == null) return;
            var theme = App.Current.Services.Theme;
            var s = App.Current.Services.Settings.Settings;

            // Fonts resolve dynamically so live font changes reach inherited text.
            if (app.TryFindResource("TextFont") is FontFamily bodyFont) RootWindow.FontFamily = bodyFont;

            // ----- Sidebar: expanded or compact icon rail -----
            var compact = theme.SidebarCompact;
            SidebarColumn.Width = new GridLength(compact ? 72 : 236);
            var labels = compact ? Visibility.Collapsed : Visibility.Visible;
            BrandText.Visibility = labels;
            NavOverline.Visibility = labels;
            NavHomeLabel.Visibility = labels;
            NavSearchLabel.Visibility = labels;
            NavLibraryLabel.Visibility = labels;
            NavSettingsLabel.Visibility = labels;
            AccountDisconnectedText.Visibility = labels;
            AccountConnectedText.Visibility = labels;
            NavDivider.Visibility = labels;
            StyleChip.Visibility = labels;
            DemoBadge.Visibility = compact ? Visibility.Collapsed : (_vm.IsDemoMode ? Visibility.Visible : Visibility.Collapsed);
            BrandPanel.Margin = compact ? new Thickness(18, 20, 8, 14) : new Thickness(20, 20, 12, 14);
            TopBarMotto.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            StyleChipTitle.Text = theme.CurrentPackName;
            StyleChipSubtitle.Text = theme.IsRetro
                ? "Phosphor deck · try Hyprland Aurora."
                : "Change the style in Settings.";

            // ----- Player layouts: floating capsule / glass islands / docked bar -----
            var chrome = app.TryFindResource("GlassChromeBrush") as Brush;
            var deep = app.TryFindResource("GlassDeepBrush") as Brush;
            var edge = app.TryFindResource("SpecularEdgeBrush") as Brush;
            var border = app.TryFindResource("BorderBrush") as Brush;
            var paneCorner = app.TryFindResource("CornerPane") is CornerRadius pc ? pc : new CornerRadius(24);
            var layout = (theme.PlayerLayout ?? "floating").ToLowerInvariant();

            if (layout == "islands")
            {
                PlayerCapsule.Background = Brushes.Transparent;
                PlayerCapsule.BorderThickness = new Thickness(0);
                PlayerCapsule.CornerRadius = new CornerRadius(0);
                PlayerCapsule.Padding = new Thickness(0, 4, 0, 8);
                PlayerCapsule.Margin = new Thickness(12, 0, 12, 0);
                foreach (var zone in new[] { InfoZone, TransportZone, UtilityZone })
                {
                    zone.Background = chrome;
                    zone.BorderBrush = edge;
                    zone.BorderThickness = new Thickness(1);
                    zone.CornerRadius = new CornerRadius(Math.Max(12, paneCorner.TopLeft * 0.8));
                    zone.Padding = new Thickness(12, 8, 12, 8);
                    zone.Margin = new Thickness(3, 0, 3, 0);
                }
            }
            else if (layout == "docked")
            {
                PlayerCapsule.Background = deep;
                PlayerCapsule.BorderThickness = new Thickness(0, 1, 0, 0);
                PlayerCapsule.BorderBrush = border;
                PlayerCapsule.CornerRadius = new CornerRadius(0);
                PlayerCapsule.Margin = new Thickness(0);
                PlayerCapsule.Padding = new Thickness(18, 12, 18, 14);
                ResetZones();
            }
            else
            {
                PlayerCapsule.Background = chrome;
                PlayerCapsule.BorderThickness = new Thickness(0, 1, 0, 0);
                PlayerCapsule.BorderBrush = edge;
                PlayerCapsule.CornerRadius = new CornerRadius(0);
                PlayerCapsule.Margin = new Thickness(0);
                PlayerCapsule.Padding = new Thickness(18, 10, 18, 10);
                ResetZones();
            }

            void ResetZones()
            {
                InfoZone.Background = Brushes.Transparent;
                TransportZone.Background = Brushes.Transparent;
                UtilityZone.Background = Brushes.Transparent;
                foreach (var zone in new[] { InfoZone, TransportZone, UtilityZone })
                {
                    zone.BorderThickness = new Thickness(0);
                    zone.CornerRadius = new CornerRadius(0);
                    zone.Margin = new Thickness(0);
                }
                InfoZone.Padding = new Thickness(2, 0, 2, 0);
                TransportZone.Padding = new Thickness(6, 0, 6, 0);
                UtilityZone.Padding = new Thickness(4, 0, 2, 0);
            }

            // ----- Accent details -----
            EqualizerBars.Visibility = theme.ShowEqualizer ? Visibility.Visible : Visibility.Collapsed;
            VinylDisc.Visibility = theme.VinylSleeve ? Visibility.Visible : Visibility.Collapsed;
            AuroraLayer.Visibility = theme.ShowAurora ? Visibility.Visible : Visibility.Collapsed;
            AuroraLayer.Opacity = string.Equals(theme.BackgroundStyle, "mesh", StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.86;
            GrainLayer.Opacity = theme.ShowGrain ? (theme.IsRetro ? 0.30 : 0.13) : 0.0;
            TopBar.CornerRadius = new CornerRadius(0);
            SidebarPane.CornerRadius = new CornerRadius(0);
            TopBarMotto.Text = theme.IsRetro
                ? "C:\\> goatify --play"
                : theme.IsQuartz ? "Liquid glass · concentric by design" : "Your music · your glass · your rules";
        }
        catch (Exception ex)
        {
            Log.Warn("Chrome layout update failed", ex);
        }
    }

    // ---------------------------------------------------------------------
    // Keep a maximized custom-chrome window inside the monitor work area
    // ---------------------------------------------------------------------

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
                mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
                mmi.MaxSize.X = info.Work.Right - info.Work.Left;
                mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    // ---------------------------------------------------------------------
    // Custom title bar
    // ---------------------------------------------------------------------

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) return;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // DragMove can throw if the mouse button was released between events.
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (MaximizeGlyph != null)
        {
            MaximizeGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DevicesPopup != null && DevicesPopup.IsOpen)
        {
            DevicesPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------------
    // Seek slider (click and drag, without snapping back)
    // ---------------------------------------------------------------------

    private void HookSeekSlider()
    {
        // Slider handles mouse-down internally when clicking the track, so listen even for handled events.
        SeekSlider.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnSeekPreviewMouseDown), true);
        SeekSlider.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnSeekPreviewMouseUp), true);
        SeekSlider.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnSeekLostMouseCapture), true);
    }

    private void OnSeekPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !_vm.Player.CanSeek) return;
        _isSeeking = true;
    }

    private void OnSeekPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_isSeeking) CommitSeek();
    }

    private void OnSeekLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isSeeking) CommitSeek();
    }

    private void CommitSeek()
    {
        if (!_isSeeking) return;
        _isSeeking = false;
        var positionMs = (int)Math.Round(SeekSlider.Value);
        _ = _vm.SeekAsync(positionMs);
    }

    private void SyncSeekSlider()
    {
        if (_isSeeking) return;
        var duration = _vm.Player.DurationMs;
        var max = duration > 0 ? (double)duration : 1.0;
        if (Math.Abs(SeekSlider.Maximum - max) > 0.5) SeekSlider.Maximum = max;
        var position = Math.Clamp((double)_vm.Player.PositionMs, 0, max);
        if (Math.Abs(SeekSlider.Value - position) > 0.5) SeekSlider.Value = position;
    }

    // ---------------------------------------------------------------------
    // Volume slider
    // ---------------------------------------------------------------------

    private void OnVolumeSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume || _volumeDebounce == null) return;
        _volumeDebounce.Stop();
        _volumeDebounce.Start();
    }

    private void OnVolumeDebounceTick(object? sender, EventArgs e)
    {
        _volumeDebounce?.Stop();
        var value = (int)Math.Round(VolumeSlider.Value);
        _ = _vm.SetVolumeAsync(value);
    }

    private void SyncVolumeSlider()
    {
        var volume = _vm.Player.VolumePercent ?? 0;
        _syncingVolume = true;
        try
        {
            if (Math.Abs(VolumeSlider.Value - volume) > 0.5) VolumeSlider.Value = volume;
        }
        finally
        {
            _syncingVolume = false;
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Player state can change on background threads (refresh loop, tray, hotkeys).
        if (!Dispatcher.CheckAccess())
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(new Action(() => OnPlayerPropertyChanged(sender, e)));
            return;
        }
        // A window hidden in the tray does not need slider updates.
        if (!IsVisible) return;
        if (e.PropertyName is null or "" or nameof(Services.PlayerState.PositionMs) or nameof(Services.PlayerState.Progress) or nameof(Services.PlayerState.DurationMs))
        {
            SyncSeekSlider();
        }

        if (e.PropertyName is null or "" or nameof(Services.PlayerState.VolumePercent))
        {
            SyncVolumeSlider();
        }
    }

    // ---------------------------------------------------------------------
    // Devices popup
    // ---------------------------------------------------------------------

    private async void OnDevicesChecked(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.LoadDevicesAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Devices load failed", ex);
        }
    }

    private void OnDeviceItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not DeviceInfo device) return;
        DevicesPopup.IsOpen = false;
        if (_vm.TransferDeviceCommand.CanExecute(device))
        {
            _vm.TransferDeviceCommand.Execute(device);
        }
    }
}
