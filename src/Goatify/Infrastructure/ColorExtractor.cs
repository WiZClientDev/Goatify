using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Goatify.Infrastructure;

/// <summary>Picks a vivid primary and a matching secondary color from album art.</summary>
public static class ColorExtractor
{
    public static (Color Primary, Color Secondary) Extract(ImageSource? image, Color fallbackPrimary, Color fallbackSecondary)
    {
        try
        {
            if (image is not BitmapSource bitmap || bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
                return (fallbackPrimary, fallbackSecondary);

            const int size = 28;
            var scale = new ScaleTransform(size / (double)bitmap.PixelWidth, size / (double)bitmap.PixelHeight);
            var scaled = new TransformedBitmap(bitmap, scale);
            var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            var w = converted.PixelWidth;
            var h = converted.PixelHeight;
            if (w == 0 || h == 0) return (fallbackPrimary, fallbackSecondary);

            var stride = w * 4;
            var pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            double colorR = 0, colorG = 0, colorB = 0, colorWeight = 0;
            double allR = 0, allG = 0, allB = 0, allWeight = 0;

            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var i = y * stride + x * 4;
                    var b = pixels[i];
                    var g = pixels[i + 1];
                    var r = pixels[i + 2];
                    var a = pixels[i + 3];
                    if (a < 128) continue;

                    var pixel = Color.FromRgb(r, g, b);
                    var (_, s, l) = ColorUtils.ToHsl(pixel);
                    var baseWeight = 0.25 + 0.75 * (1.0 - Math.Abs(l - 0.5) * 1.6);
                    allR += r * baseWeight;
                    allG += g * baseWeight;
                    allB += b * baseWeight;
                    allWeight += baseWeight;

                    if (l < 0.07 || l > 0.94 || s < 0.22) continue;
                    var weight = s * s * (0.35 + 2.2 * l * (1.0 - l));
                    if (weight <= 0) continue;
                    colorR += r * weight;
                    colorG += g * weight;
                    colorB += b * weight;
                    colorWeight += weight;
                }
            }

            Color average;
            if (colorWeight > 0.01)
            {
                average = Color.FromRgb(
                    (byte)Math.Clamp(colorR / colorWeight, 0, 255),
                    (byte)Math.Clamp(colorG / colorWeight, 0, 255),
                    (byte)Math.Clamp(colorB / colorWeight, 0, 255));
            }
            else if (allWeight > 0)
            {
                average = Color.FromRgb(
                    (byte)Math.Clamp(allR / allWeight, 0, 255),
                    (byte)Math.Clamp(allG / allWeight, 0, 255),
                    (byte)Math.Clamp(allB / allWeight, 0, 255));
            }
            else
            {
                return (fallbackPrimary, fallbackSecondary);
            }

            var (hue, sat, lum) = ColorUtils.ToHsl(average);
            sat = Math.Clamp(Math.Max(sat, 0.58), 0.52, 0.84);
            lum = Math.Clamp(lum, 0.48, 0.62);
            // Very grey artwork keeps the app accent instead of producing a dull tint.
            if (sat < 0.12 && colorWeight <= 0.01)
            {
                var (fh, fs, fl) = ColorUtils.ToHsl(fallbackPrimary);
                hue = fh;
                sat = fs;
                lum = fl;
            }

            var primary = ColorUtils.FromHsl(hue, sat, lum);
            var secondary = ColorUtils.FromHsl(hue + 38, Math.Clamp(sat * 0.9, 0.45, 0.8), Math.Clamp(lum - 0.04, 0.4, 0.6));
            return (primary, secondary);
        }
        catch
        {
            return (fallbackPrimary, fallbackSecondary);
        }
    }
}
