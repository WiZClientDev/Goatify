using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services;

namespace Goatify.Views.Widgets;

public partial class AlbumCardWidgetView : UserControl, IWidgetView
{
    private readonly PlayerState _player;
    private readonly PlaybackService _playback;
    private DropShadowEffect? _shadow;
    private bool _showProgress = true;
    private bool _isSeeking;
    private bool _pointerSeeking;
    private bool _suppressSlider;
    private bool _hooked;

    public AlbumCardWidgetView(PlayerState player, PlaybackService playback)
    {
        _player = player;
        _playback = playback;
        InitializeComponent();
        DataContext = player;

        // handledEventsToo=true: Slider handles track clicks itself (IsMoveToPointEnabled), so we still
        // need to see the press and release to turn a click into a single seek command.
        SeekSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnThumbDragStarted), true);
        SeekSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnThumbDragCompleted), true);
        SeekSlider.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnSeekPointerDown), true);
        SeekSlider.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnSeekPointerUp), true);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        SetOptions(false, true, false);
        UpdateProgressVisibility();
        SyncFromPlayer();
    }

    public event EventHandler? LockToggleRequested;
    public event EventHandler? HideRequested;

    public void SetOptions(bool locked, bool showProgress, bool reduceEffects)
    {
        _showProgress = showProgress;

        LockButton.Content = locked ? "\uE785" : "\uE72E";
        LockButton.ToolTip = locked ? "Unlock widgets" : "Lock widgets";
        HideButton.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;

        UpdateProgressVisibility();

        if (reduceEffects)
        {
            Frame.Effect = null;
            return;
        }

        _shadow ??= new DropShadowEffect
        {
            BlurRadius = 24,
            ShadowDepth = 5,
            Direction = 270,
            Opacity = 0.48,
            Color = Colors.Black,
            RenderingBias = RenderingBias.Performance
        };
        Frame.Effect = _shadow;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hooked)
        {
            _player.PropertyChanged += OnPlayerPropertyChanged;
            _hooked = true;
        }
        UpdateProgressVisibility();
        SyncFromPlayer();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hooked)
        {
            _player.PropertyChanged -= OnPlayerPropertyChanged;
            _hooked = false;
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(new Action(() => OnPlayerPropertyChanged(sender, e)));
            return;
        }
        if (e.PropertyName is null or "" or nameof(PlayerState.HasTrack) or nameof(PlayerState.DurationMs))
        {
            UpdateProgressVisibility();
        }

        if (e.PropertyName is null or "" or nameof(PlayerState.PositionMs) or nameof(PlayerState.Progress) or
            nameof(PlayerState.PositionText) or nameof(PlayerState.DurationMs))
        {
            if (!_isSeeking) SyncFromPlayer();
        }
    }

    private void SyncFromPlayer()
    {
        if (!_player.HasTrack || _player.DurationMs <= 0)
        {
            _suppressSlider = true;
            SeekSlider.Value = 0;
            _suppressSlider = false;
            PositionLabel.Text = "0:00";
            return;
        }

        _suppressSlider = true;
        SeekSlider.Value = Math.Clamp(_player.Progress, 0, 1);
        _suppressSlider = false;
        PositionLabel.Text = _player.PositionText;
    }

    private void UpdateProgressVisibility()
    {
        var visible = _showProgress && _player.HasTrack;
        if (!visible && _isSeeking)
        {
            _isSeeking = false;
            _pointerSeeking = false;
        }
        ProgressRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSeekPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !SeekSlider.IsEnabled) return;
        _isSeeking = true;
        _pointerSeeking = true;
    }

    private void OnSeekPointerUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_pointerSeeking) CommitSeek();
    }

    private void OnThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (!SeekSlider.IsEnabled) return;
        _isSeeking = true;
        _pointerSeeking = true;
    }

    private void OnThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        CommitSeek();
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSlider) return;
        if (_isSeeking && _player.DurationMs > 0)
        {
            var previewMs = (int)Math.Round(Math.Clamp(SeekSlider.Value, 0, 1) * _player.DurationMs);
            PositionLabel.Text = TimeUtil.Format(previewMs);
        }
    }

    private void CommitSeek()
    {
        if (!_isSeeking)
        {
            _pointerSeeking = false;
            return;
        }

        _isSeeking = false;
        _pointerSeeking = false;
        if (_player.DurationMs <= 0) return;

        var targetMs = (int)Math.Round(Math.Clamp(SeekSlider.Value, 0, 1) * _player.DurationMs);
        _ = _playback.SeekAsync(targetMs);
    }

    private void Lock_Click(object sender, RoutedEventArgs e)
        => LockToggleRequested?.Invoke(this, EventArgs.Empty);

    private void Hide_Click(object sender, RoutedEventArgs e)
        => HideRequested?.Invoke(this, EventArgs.Empty);

    private async void Shuffle_Click(object sender, RoutedEventArgs e)
        => await _playback.SetShuffleAsync(!_player.IsShuffleOn);

    private async void Repeat_Click(object sender, RoutedEventArgs e)
    {
        var next = _player.Repeat switch
        {
            RepeatMode.Off => RepeatMode.Context,
            RepeatMode.Context => RepeatMode.Track,
            _ => RepeatMode.Off
        };
        await _playback.SetRepeatAsync(next);
    }

    private async void Like_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CanLike) await _playback.ToggleSavedAsync();
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await _playback.PreviousAsync();
    private async void PlayPause_Click(object sender, RoutedEventArgs e) => await _playback.PlayPauseAsync();
    private async void Next_Click(object sender, RoutedEventArgs e) => await _playback.NextAsync();
}
