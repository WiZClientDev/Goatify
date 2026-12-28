using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Goatify.Views.Shell;

/// <summary>Album artwork with rounded corners. Loads from an ImageSource or asynchronously from a URL.</summary>
public partial class RoundedArt : UserControl
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(RoundedArt), new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(ImageSource), typeof(RoundedArt), new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(CornerRadius), typeof(RoundedArt), new PropertyMetadata(new CornerRadius(12)));

    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.Register(
        nameof(DecodeWidth), typeof(int), typeof(RoundedArt), new PropertyMetadata(320));

    public static readonly DependencyProperty GlyphSizeProperty = DependencyProperty.Register(
        nameof(GlyphSize), typeof(double), typeof(RoundedArt), new PropertyMetadata(22.0));

    private int _generation;

    public RoundedArt()
    {
        InitializeComponent();
    }

    public string? Url
    {
        get => (string?)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public CornerRadius Radius
    {
        get => (CornerRadius)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    public int DecodeWidth
    {
        get => (int)GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    public double GlyphSize
    {
        get => (double)GetValue(GlyphSizeProperty);
        set => SetValue(GlyphSizeProperty, value);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((RoundedArt)d).Reload();
    }

    private void Reload()
    {
        var generation = ++_generation;

        var direct = Source;
        if (direct != null)
        {
            ApplyImage(direct);
            return;
        }

        var url = Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            ApplyImage(null);
            return;
        }

        _ = LoadAsync(url, Math.Clamp(DecodeWidth, 32, 1024), generation);
    }

    private async Task LoadAsync(string url, int decodeWidth, int generation)
    {
        ImageSource? image = null;
        try
        {
            var art = (Application.Current as App)?.Services?.Artwork;
            if (art != null) image = await art.GetAsync(url, decodeWidth);
        }
        catch
        {
            // A missing cover falls back to the placeholder.
        }

        if (generation != _generation) return;
        ApplyImage(image);
    }

    private void ApplyImage(ImageSource? image)
    {
        if (image == null)
        {
            Cover.Opacity = 0;
            Cover.Background = null;
            return;
        }

        Cover.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        Cover.Opacity = 1;
    }
}
