using System.Windows;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services;

namespace Goatify.Views.Widgets;

/// <summary>
/// Keeps the enabled desktop widget windows in sync with settings. All windows are
/// lightweight native WPF windows; nothing is rebuilt unless a widget is turned on or off.
/// </summary>
public sealed class WidgetManager : IDisposable
{
    private readonly SettingsService _settings;
    private readonly PlayerState _player;
    private readonly PlaybackService _playback;
    private readonly Dictionary<WidgetKind, WidgetHostWindow> _windows = new();
    private ControlWheelWindow? _wheelWindow;

    private bool _initialized;
    private bool _disposed;
    private bool _temporarilyHidden;
    private (bool Wheel, bool Pill, bool Bar, bool Card) _lastEnabled;
    private (bool Wheel, bool Pill, bool Bar, bool Card, bool Locked, bool Progress, bool ReduceEffects, bool Topmost, string Style, bool Hover, bool Large)? _lastSyncKey;

    public WidgetManager(SettingsService settings, PlayerState player, PlaybackService playback, ThemeService theme)
    {
        _settings = settings;
        _player = player;
        _playback = playback;
        _ = theme; // Theme colors reach widgets through DynamicResource brushes.
    }

    public event EventHandler? OpenMainRequested;

    public bool AnyVisible => (_wheelWindow?.IsVisible ?? false) || _windows.Values.Any(w => w.IsVisible);

    public void Initialize()
    {
        if (_initialized || _disposed) return;
        _initialized = true;
        _settings.Changed += OnSettingsChanged;
        SyncWithSettings();
    }

    public void SyncWithSettings()
    {
        if (!_initialized || _disposed) return;
        if (!EnsureUiThread(SyncWithSettings)) return;

        try
        {
            var s = _settings.Settings;
            // Slider drags raise Changed ~100 times a second. Skip the whole widget sync when
            // nothing a widget reads has changed.
            var syncKey = (s.ShowControlWheel, s.ShowMiniPill, s.ShowCompactBar, s.ShowAlbumCard,
                s.WidgetsLocked, s.ShowWidgetProgress, s.ReduceEffects, s.WidgetsTopmost,
                s.WheelStyle ?? "", s.WheelHoverExpand, s.WheelLargeTargets);
            if (syncKey == _lastSyncKey) return;
            var enabled = (s.ShowControlWheel, s.ShowMiniPill, s.ShowCompactBar, s.ShowAlbumCard);

            // Explicitly turning a widget on in Settings or the tray always makes it visible again.
            if ((enabled.ShowControlWheel && !_lastEnabled.Wheel) ||
                (enabled.ShowMiniPill && !_lastEnabled.Pill) ||
                (enabled.ShowCompactBar && !_lastEnabled.Bar) ||
                (enabled.ShowAlbumCard && !_lastEnabled.Card))
            {
                _temporarilyHidden = false;
            }

            SyncWheel(s);
            SyncWindow(WidgetKind.Pill, s.ShowMiniPill, WidgetHostWindow.PillWidth, WidgetHostWindow.PillHeight, s);
            SyncWindow(WidgetKind.CompactBar, s.ShowCompactBar, WidgetHostWindow.BarWidth, WidgetHostWindow.BarHeight, s);
            SyncWindow(WidgetKind.AlbumCard, s.ShowAlbumCard, WidgetHostWindow.CardWidth, WidgetHostWindow.CardHeight, s);

            _lastEnabled = enabled;
            _lastSyncKey = syncKey;
        }
        catch (Exception ex)
        {
            Log.Error("WidgetManager sync failed", ex);
        }
    }

    private void SyncWheel(AppSettings s)
    {
        if (s.ShowControlWheel)
        {
            if (_wheelWindow == null)
            {
                var isDeck = string.Equals(s.WheelStyle, "deck", StringComparison.OrdinalIgnoreCase);
                var anchorWidth = isDeck ? ControlWheelWindow.DeckCollapsedWidth : ControlWheelWindow.KnobWidth;
                var anchorHeight = isDeck ? ControlWheelWindow.DeckCollapsedHeight : ControlWheelWindow.KnobHeight;
                var (left, top) = ResolvePosition(WidgetKind.ControlWheel, anchorWidth, anchorHeight, s);
                var window = new ControlWheelWindow(_player, _playback, _settings, left, top);
                window.OpenMainRequested += (_, _) => OpenMainRequested?.Invoke(this, EventArgs.Empty);
                _wheelWindow = window;
                window.ApplyOptions(s.WidgetsLocked, s.ShowWidgetProgress, s.ReduceEffects, s.WidgetsTopmost,
                    s.WheelStyle, s.WheelHoverExpand, s.WheelLargeTargets);
                window.Show();
            }
            else
            {
                _wheelWindow.ApplyOptions(s.WidgetsLocked, s.ShowWidgetProgress, s.ReduceEffects, s.WidgetsTopmost,
                    s.WheelStyle, s.WheelHoverExpand, s.WheelLargeTargets);
                if (!_temporarilyHidden && !_wheelWindow.IsVisible)
                {
                    _wheelWindow.Show();
                }
            }
        }
        else if (_wheelWindow != null)
        {
            var window = _wheelWindow;
            _wheelWindow = null;
            try { window.Close(); } catch (Exception ex) { Log.Warn("Closing control wheel failed", ex); }
        }
    }

    private void SyncWindow(WidgetKind kind, bool enabled, double width, double height, AppSettings s)
    {
        if (enabled)
        {
            if (!_windows.TryGetValue(kind, out var window))
            {
                window = new WidgetHostWindow(kind, _player, _playback, _settings);
                window.OpenMainRequested += (_, _) => OpenMainRequested?.Invoke(this, EventArgs.Empty);
                window.LockRequested += (_, _) => ToggleLockFromWidget();
                window.HideRequested += (_, _) => HideWidget(kind);

                var (left, top) = ResolvePosition(kind, width, height, s);
                window.Left = left;
                window.Top = top;

                _windows[kind] = window;
                window.Show();
            }

            window.ApplyOptions(s.WidgetsLocked, s.ShowWidgetProgress, s.ReduceEffects, s.WidgetsTopmost);

            if (!_temporarilyHidden && !window.IsVisible)
            {
                window.Show();
            }
        }
        else if (_windows.TryGetValue(kind, out var window))
        {
            _windows.Remove(kind);
            try { window.Close(); } catch (Exception ex) { Log.Warn("Closing widget failed", ex); }
        }
    }

    private void ToggleLockFromWidget()
    {
        _settings.Update(s => s.WidgetsLocked = !s.WidgetsLocked);
    }

    private void HideWidget(WidgetKind kind)
    {
        if (_settings.Settings.WidgetsLocked) return;
        _settings.Update(s =>
        {
            switch (kind)
            {
                case WidgetKind.ControlWheel: s.ShowControlWheel = false; break;
                case WidgetKind.Pill: s.ShowMiniPill = false; break;
                case WidgetKind.CompactBar: s.ShowCompactBar = false; break;
                case WidgetKind.AlbumCard: s.ShowAlbumCard = false; break;
            }
        });
    }

    public void ShowAll()
    {
        if (!_initialized || _disposed) return;
        if (!EnsureUiThread(ShowAll)) return;

        _temporarilyHidden = false;
        var s = _settings.Settings;
        if (!s.ShowControlWheel && !s.ShowMiniPill && !s.ShowCompactBar && !s.ShowAlbumCard)
        {
            // The global show/hide shortcut should always have something to show.
            _settings.Update(settings => settings.ShowControlWheel = true);
        }

        SyncWithSettings();
        if (_wheelWindow != null && !_wheelWindow.IsVisible) _wheelWindow.Show();
        foreach (var window in _windows.Values)
        {
            if (!window.IsVisible) window.Show();
        }
    }

    public void HideAll()
    {
        if (_disposed) return;
        if (!EnsureUiThread(HideAll)) return;

        _temporarilyHidden = true;
        if (_wheelWindow != null)
        {
            if (_wheelWindow.IsExpanded) _wheelWindow.CollapseFromOutside();
            if (_wheelWindow.IsVisible) _wheelWindow.Hide();
        }
        foreach (var window in _windows.Values)
        {
            if (window.IsVisible) window.Hide();
        }
    }

    public void ToggleVisible()
    {
        if (AnyVisible) HideAll();
        else ShowAll();
    }

    public void SetLocked(bool locked)
    {
        _settings.Update(s => s.WidgetsLocked = locked);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        // App.xaml.cs also calls SyncWithSettings; this keeps the manager self-contained.
        SyncWithSettings();
    }

    private bool EnsureUiThread(Action continuation)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) return true;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed) continuation();
        }));
        return false;
    }

    private static (double Left, double Top) ResolvePosition(WidgetKind kind, double width, double height, AppSettings settings)
    {
        var key = kind.ToString();
        if (settings.WidgetPositions != null &&
            settings.WidgetPositions.TryGetValue(key, out var saved) &&
            saved != null &&
            double.IsFinite(saved.Left) &&
            double.IsFinite(saved.Top))
        {
            return WidgetNative.ClampToVirtualScreen(saved.Left, saved.Top, width, height);
        }

        var work = SystemParameters.WorkArea;
        return kind switch
        {
            WidgetKind.ControlWheel => WidgetNative.ClampToVirtualScreen(
                work.Right - width - 24, work.Top + work.Height * 0.58, width, height),
            WidgetKind.Pill => WidgetNative.ClampToVirtualScreen(
                work.Right - width - 8, work.Bottom - height - 2, width, height),
            WidgetKind.CompactBar => WidgetNative.ClampToVirtualScreen(
                work.Right - width - 8, work.Top + 4, width, height),
            _ => WidgetNative.ClampToVirtualScreen(
                work.Right - width - 8,
                work.Top + (settings.ShowCompactBar ? 140 : 16),
                width, height)
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        if (_wheelWindow != null)
        {
            try { _wheelWindow.Close(); } catch { /* ignore */ }
            _wheelWindow = null;
        }
        foreach (var window in _windows.Values.ToList())
        {
            try { window.Close(); } catch { /* ignore */ }
        }
        _windows.Clear();
    }
}
