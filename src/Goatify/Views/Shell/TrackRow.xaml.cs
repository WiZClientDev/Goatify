using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Goatify.Models;

namespace Goatify.Views.Shell;

/// <summary>A hoverable song row. The whole row is a button that asks the view model to play the track.</summary>
public partial class TrackRow : UserControl
{
    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Track), typeof(TrackRow), new PropertyMetadata(null, OnTrackChanged));

    public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(
        nameof(Index), typeof(int), typeof(TrackRow), new PropertyMetadata(0, OnIndexChanged));

    public static readonly DependencyProperty ShowIndexProperty = DependencyProperty.Register(
        nameof(ShowIndex), typeof(bool), typeof(TrackRow), new PropertyMetadata(false, OnShowIndexChanged));

    public static readonly DependencyProperty PlayCommandProperty = DependencyProperty.Register(
        nameof(PlayCommand), typeof(ICommand), typeof(TrackRow), new PropertyMetadata(null));

    public TrackRow()
    {
        InitializeComponent();
        // Index 0 equals the default, so the callback does not fire for the first row.
        IndexLabel.Text = (Index + 1).ToString("00");
    }

    public Track? Track
    {
        get => (Track?)GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public int Index
    {
        get => (int)GetValue(IndexProperty);
        set => SetValue(IndexProperty, value);
    }

    public bool ShowIndex
    {
        get => (bool)GetValue(ShowIndexProperty);
        set => SetValue(ShowIndexProperty, value);
    }

    public ICommand? PlayCommand
    {
        get => (ICommand?)GetValue(PlayCommandProperty);
        set => SetValue(PlayCommandProperty, value);
    }

    private static void OnTrackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var row = (TrackRow)d;
        var track = e.NewValue as Track;
        row.Cover.Url = track?.AlbumArtUrl ?? "";
        row.RowButton.ToolTip = track == null ? null : $"{track.Title} — {track.Artist}";
        AutomationProperties.SetName(row.RowButton, track == null ? "" : $"Play {track.Title} by {track.Artist}");
    }

    private static void OnIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var row = (TrackRow)d;
        row.IndexLabel.Text = (row.Index + 1).ToString("00");
    }

    private static void OnShowIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var row = (TrackRow)d;
        row.IndexLabel.Visibility = row.ShowIndex ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRowClick(object sender, RoutedEventArgs e)
    {
        if (Track != null && PlayCommand?.CanExecute(Track) == true)
        {
            PlayCommand.Execute(Track);
        }
    }
}
