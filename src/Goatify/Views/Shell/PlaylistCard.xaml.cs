using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Goatify.Models;

namespace Goatify.Views.Shell;

/// <summary>Playlist cover card. Clicking the cover opens the playlist; the hover play button starts it.</summary>
public partial class PlaylistCard : UserControl
{
    public static readonly DependencyProperty PlaylistProperty = DependencyProperty.Register(
        nameof(Playlist), typeof(PlaylistSummary), typeof(PlaylistCard), new PropertyMetadata(null, OnPlaylistChanged));

    public static readonly DependencyProperty OpenCommandProperty = DependencyProperty.Register(
        nameof(OpenCommand), typeof(ICommand), typeof(PlaylistCard), new PropertyMetadata(null));

    public static readonly DependencyProperty PlayCommandProperty = DependencyProperty.Register(
        nameof(PlayCommand), typeof(ICommand), typeof(PlaylistCard), new PropertyMetadata(null));

    public PlaylistCard()
    {
        InitializeComponent();
    }

    public PlaylistSummary? Playlist
    {
        get => (PlaylistSummary?)GetValue(PlaylistProperty);
        set => SetValue(PlaylistProperty, value);
    }

    public ICommand? OpenCommand
    {
        get => (ICommand?)GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    public ICommand? PlayCommand
    {
        get => (ICommand?)GetValue(PlayCommandProperty);
        set => SetValue(PlayCommandProperty, value);
    }

    private static void OnPlaylistChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var card = (PlaylistCard)d;
        var playlist = e.NewValue as PlaylistSummary;
        if (playlist == null)
        {
            card.Cover.Url = "";
            card.NameText.Text = "";
            card.DescText.Text = "";
            card.CountText.Text = "";
            return;
        }

        card.Cover.Url = playlist.ImageUrl;
        AutomationProperties.SetName(card.OpenButton, $"Open playlist {playlist.Name}");
        AutomationProperties.SetName(card.PlayButton, $"Play playlist {playlist.Name}");
        card.NameText.Text = playlist.Name;
        card.NameText.ToolTip = playlist.Name;
        card.DescText.Text = string.IsNullOrWhiteSpace(playlist.Description)
            ? (string.IsNullOrWhiteSpace(playlist.OwnerName) ? "Playlist" : $"By {playlist.OwnerName}")
            : playlist.Description;
        card.CountText.Text = string.IsNullOrWhiteSpace(playlist.OwnerName)
            ? playlist.TrackCountText
            : $"{playlist.TrackCountText}  ·  {playlist.OwnerName}";
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (Playlist != null && OpenCommand?.CanExecute(Playlist) == true)
        {
            OpenCommand.Execute(Playlist);
        }
    }

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (Playlist != null && PlayCommand?.CanExecute(Playlist) == true)
        {
            PlayCommand.Execute(Playlist);
        }
    }
}
