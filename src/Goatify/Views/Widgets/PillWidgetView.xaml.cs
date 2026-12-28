using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Goatify.Services;

namespace Goatify.Views.Widgets;

public partial class PillWidgetView : UserControl, IWidgetView
{
    private readonly PlaybackService _playback;
    private DropShadowEffect? _shadow;

    public PillWidgetView(PlayerState player, PlaybackService playback)
    {
        _playback = playback;
        InitializeComponent();
        DataContext = player;
        SetOptions(false, true, false);
    }

    public event EventHandler? LockToggleRequested
    {
        add { }
        remove { }
    }

    public event EventHandler? HideRequested
    {
        add { }
        remove { }
    }

    public void SetOptions(bool locked, bool showProgress, bool reduceEffects)
    {
        _ = locked;
        _ = showProgress;
        if (reduceEffects)
        {
            Frame.Effect = null;
            return;
        }

        _shadow ??= new DropShadowEffect
        {
            BlurRadius = 22,
            ShadowDepth = 5,
            Direction = 270,
            Opacity = 0.45,
            Color = Colors.Black,
            RenderingBias = RenderingBias.Performance
        };
        Frame.Effect = _shadow;
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await _playback.PreviousAsync();
    private async void PlayPause_Click(object sender, RoutedEventArgs e) => await _playback.PlayPauseAsync();
    private async void Next_Click(object sender, RoutedEventArgs e) => await _playback.NextAsync();
}
