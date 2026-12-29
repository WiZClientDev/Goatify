using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services;
using Goatify.Services.Platform;
using Goatify.Views;

namespace Goatify;

public partial class App : Application
{
    private const string MutexName = @"Local\Goatify.SpotifyDesktop.SingleInstance";
    private const string ShowEventName = @"Local\Goatify.SpotifyDesktop.Show";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private MainWindow? _mainWindow;
    private bool _isQuitting;
    private bool _ownsMutex;

    public static new App Current => (App)Application.Current;

    public AppServices Services { get; private set; } = null!;
    public bool IsDemoMode { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            var args = e.Args;
            IsDemoMode = args.Any(a => string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase));

            if (!IsDemoMode && !AcquireSingleInstance())
            {
                Shutdown(0);
                return;
            }

            Services = new AppServices(IsDemoMode);
            var settings = Services.Settings.Settings;
            var startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                                 || settings.StartMinimized;

            _ = Services.InitializeAsync();

            Services.Widgets.OpenMainRequested += (_, _) => ShowMainWindow();
            WireServices();

            if (!startMinimized)
            {
                var window = EnsureMainWindow();
                window.Show();
                window.Activate();
            }
            else if (!settings.FirstTrayHintShown)
            {
                Services.Settings.Update(s => s.FirstTrayHintShown = true);
                Services.Tray.ShowBalloon("Goatify is running", "Use the tray icon or your desktop control wheel to play music.");
            }

            // Desktop widgets are not needed for the first frame. Build them after the shell is shown.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try
                {
                    Services.Widgets.Initialize();
                }
                catch (Exception ex)
                {
                    Log.Error("Widgets init failed", ex);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Error("Fatal startup error", ex);
            MessageBox.Show(
                "Goatify could not start.\n\n" + ex.Message + "\n\nDetails were written to %LOCALAPPDATA%\\Goatify\\logs\\goatify.log.",
                "Goatify", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void WireServices()
    {
        var s = Services.Settings.Settings;

        Services.Tray.Initialize(s.ShowControlWheel, s.ShowMiniPill, s.ShowCompactBar, s.ShowAlbumCard, s.WidgetsLocked, Services.Player.IsPlaying);
        Services.Tray.ShowRequested += (_, _) => ShowMainWindow();
        Services.Tray.ExitRequested += (_, _) => Quit();
        Services.Tray.PlayPauseRequested += async (_, _) => await Services.Playback.PlayPauseAsync();
        Services.Tray.NextRequested += async (_, _) => await Services.Playback.NextAsync();
        Services.Tray.PreviousRequested += async (_, _) => await Services.Playback.PreviousAsync();
        Services.Tray.WidgetToggleRequested += (_, e) =>
        {
            Services.Settings.Update(settings =>
            {
                switch (e.Kind)
                {
                    case WidgetKind.ControlWheel: settings.ShowControlWheel = e.Enabled; break;
                    case WidgetKind.Pill: settings.ShowMiniPill = e.Enabled; break;
                    case WidgetKind.CompactBar: settings.ShowCompactBar = e.Enabled; break;
                    case WidgetKind.AlbumCard: settings.ShowAlbumCard = e.Enabled; break;
                }
            });
        };
        Services.Tray.LockWidgetsToggleRequested += (_, _) =>
            Services.Settings.Update(settings => settings.WidgetsLocked = !settings.WidgetsLocked);

        Services.Hotkeys.Initialize();
        Services.Hotkeys.SetEnabled(s.UseGlobalHotkeys);
        Services.Hotkeys.PlayPausePressed += async (_, _) => await Services.Playback.PlayPauseAsync();
        Services.Hotkeys.NextPressed += async (_, _) => await Services.Playback.NextAsync();
        Services.Hotkeys.PreviousPressed += async (_, _) => await Services.Playback.PreviousAsync();
        Services.Hotkeys.VolumeUpPressed += async (_, _) =>
        {
            var current = Services.Player.VolumePercent ?? 70;
            await Services.Playback.SetVolumeAsync(Math.Min(100, current + 5));
        };
        Services.Hotkeys.VolumeDownPressed += async (_, _) =>
        {
            var current = Services.Player.VolumePercent ?? 70;
            await Services.Playback.SetVolumeAsync(Math.Max(0, current - 5));
        };
        Services.Hotkeys.ToggleWidgetsPressed += (_, _) => Services.Widgets.ToggleVisible();

        Services.Player.PropertyChanged += OnPlayerPropertyChanged;
        Services.Settings.Changed += OnSettingsChanged;

        try
        {
            Services.Startup.Reconcile(s.LaunchAtStartup);
        }
        catch (Exception ex)
        {
            Log.Warn("Startup reconcile failed", ex);
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(PlayerState.IsPlaying) or nameof(PlayerState.Title) or nameof(PlayerState.Artist))
        {
            var p = Services.Player;
            Services.Tray.UpdatePlayback(p.IsPlaying, p.Title, p.Artist);
        }
    }

    private bool _settingsWired;
    private bool _lastLaunchAtStartup;
    private bool _lastHotkeys;
    private bool _lastWidgetsLocked;
    private (bool Wheel, bool Pill, bool Bar, bool Card) _lastWidgets;

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        // Settings change on every slider tick. Only touch the tray, autostart and hotkeys
        // when one of their own values changed; everything else is handled by its owner.
        var s = Services.Settings.Settings;
        try { Services.Widgets.SyncWithSettings(); } catch (Exception ex) { Log.Error("Widget sync failed", ex); }
        var widgets = (s.ShowControlWheel, s.ShowMiniPill, s.ShowCompactBar, s.ShowAlbumCard);
        if (!_settingsWired || widgets != _lastWidgets || s.WidgetsLocked != _lastWidgetsLocked)
        {
            try { Services.Tray.UpdateWidgets(s.ShowControlWheel, s.ShowMiniPill, s.ShowCompactBar, s.ShowAlbumCard, s.WidgetsLocked); } catch { }
        }
        if (!_settingsWired || s.LaunchAtStartup != _lastLaunchAtStartup)
        {
            try { Services.Startup.Reconcile(s.LaunchAtStartup); } catch (Exception ex) { Log.Warn("Startup update failed", ex); }
        }
        if (!_settingsWired || s.UseGlobalHotkeys != _lastHotkeys)
        {
            try { Services.Hotkeys.SetEnabled(s.UseGlobalHotkeys); } catch (Exception ex) { Log.Warn("Hotkey update failed", ex); }
        }
        _settingsWired = true;
        _lastWidgets = widgets;
        _lastWidgetsLocked = s.WidgetsLocked;
        _lastLaunchAtStartup = s.LaunchAtStartup;
        _lastHotkeys = s.UseGlobalHotkeys;
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_isQuitting) return;

        if (Services.Settings.Settings.CloseToTray)
        {
            e.Cancel = true;
            _mainWindow?.Hide();
            if (!Services.Settings.Settings.FirstTrayHintShown)
            {
                Services.Settings.Update(s => s.FirstTrayHintShown = true);
                Services.Tray.ShowBalloon("Goatify is still running", "Use the tray icon or your desktop control wheel to play music.");
            }
            return;
        }

        e.Cancel = true;
        Dispatcher.BeginInvoke(Quit);
    }

    public void ShowMainWindow()
    {
        if (_isQuitting) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ShowMainWindow);
            return;
        }

        // The main window is built on first use. A tray-only start keeps the window out of memory.
        var window = EnsureMainWindow();
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.ShowInTaskbar = true;
        window.Activate();
        // Briefly toggling Topmost nudges Windows to bring the window to the front.
        window.Topmost = true;
        window.Topmost = false;
        window.Activate();
        window.Focus();
    }

    private MainWindow EnsureMainWindow()
    {
        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            _mainWindow.Closing += OnMainWindowClosing;
        }
        return _mainWindow;
    }

    public void Quit()
    {
        if (_isQuitting) return;
        _isQuitting = true;
        try
        {
            if (_mainWindow != null)
            {
                _mainWindow.Closing -= OnMainWindowClosing;
                _mainWindow.Close();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Closing main window failed", ex);
        }
        Shutdown(0);
    }

    private bool AcquireSingleInstance()
    {
        _instanceMutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(ShowEventName);
                existing.Set();
            }
            catch
            {
                // The first instance may still be starting up.
            }
            _instanceMutex.Dispose();
            _instanceMutex = null;
            return false;
        }

        _ownsMutex = true;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var waitHandle = _showEvent;
        _ = Task.Run(() =>
        {
            try
            {
                while (waitHandle.WaitOne())
                {
                    if (_isQuitting) break;
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
            }
            catch
            {
                // Handle disposed during shutdown.
            }
        });
        return true;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
        try
        {
            MessageBox.Show(
                "Goatify hit an unexpected error.\n\n" + e.Exception.Message +
                "\n\nThe details were saved to %LOCALAPPDATA%\\Goatify\\logs\\goatify.log.",
                "Goatify", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch
        {
            // Ignore message box failures.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isQuitting = true;
        try { _showEvent?.Set(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        _showEvent = null;

        if (Services != null)
        {
            try { Services.Dispose(); } catch (Exception ex) { Log.Warn("Service dispose failed", ex); }
            Services = null!;
        }

        if (_instanceMutex != null)
        {
            if (_ownsMutex)
            {
                try { _instanceMutex.ReleaseMutex(); } catch { }
            }
            try { _instanceMutex.Dispose(); } catch { }
            _instanceMutex = null;
        }

        base.OnExit(e);
    }
}
