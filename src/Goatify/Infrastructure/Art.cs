using System.Windows;
using System.Windows.Controls;

namespace Goatify.Infrastructure;

/// <summary>
/// Attached properties for asynchronous artwork loading:
/// <c>infra:Art.Url="{Binding AlbumArtUrl}" infra:Art.DecodeWidth="120"</c>.
/// </summary>
public static class Art
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url", typeof(string), typeof(Art), new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.RegisterAttached(
        "DecodeWidth", typeof(int), typeof(Art), new PropertyMetadata(256, OnSourceChanged));

    private static readonly DependencyProperty GenerationProperty = DependencyProperty.RegisterAttached(
        "Generation", typeof(int), typeof(Art), new PropertyMetadata(0));

    public static string? GetUrl(DependencyObject obj) => (string?)obj.GetValue(UrlProperty);
    public static void SetUrl(DependencyObject obj, string? value) => obj.SetValue(UrlProperty, value);

    public static int GetDecodeWidth(DependencyObject obj) => (int)obj.GetValue(DecodeWidthProperty);
    public static void SetDecodeWidth(DependencyObject obj, int value) => obj.SetValue(DecodeWidthProperty, value);

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image) return;
        var generation = (int)image.GetValue(GenerationProperty) + 1;
        image.SetValue(GenerationProperty, generation);
        _ = LoadAsync(image, generation);
    }

    private static async Task LoadAsync(Image image, int generation)
    {
        var url = GetUrl(image);
        var width = Math.Clamp(GetDecodeWidth(image), 32, 1024);
        if (string.IsNullOrWhiteSpace(url))
        {
            if ((int)image.GetValue(GenerationProperty) == generation) image.Source = null;
            return;
        }

        var art = (Application.Current as App)?.Services?.Artwork;
        if (art == null) return;

        var source = await art.GetAsync(url, width);
        if ((int)image.GetValue(GenerationProperty) != generation) return;
        image.Source = source;
    }
}
