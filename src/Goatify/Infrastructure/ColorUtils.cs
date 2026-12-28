using System.Globalization;
using System.Windows.Media;

namespace Goatify.Infrastructure;

public static class ColorUtils
{
    public static Color FromHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var text = hex.Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        try
        {
            var obj = ColorConverter.ConvertFromString(text);
            if (obj is Color color) return color;
        }
        catch
        {
            // Fall through to the fallback color.
        }
        return fallback;
    }

    public static Color FromHex(string hex, string fallbackHex)
        => FromHex(hex, FromHex(fallbackHex, Color.FromRgb(0x8B, 0x5C, 0xF6)));

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    public static bool IsValidHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var text = hex.Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        if (text.Length != 7) return false;
        return int.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);
    }

    public static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    public static Color Mix(Color a, Color b, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * amount),
            (byte)Math.Round(a.R + (b.R - a.R) * amount),
            (byte)Math.Round(a.G + (b.G - a.G) * amount),
            (byte)Math.Round(a.B + (b.B - a.B) * amount));
    }

    public static Color Lighten(Color color, double amount) => Mix(color, Color.FromRgb(255, 255, 255), amount);
    public static Color Darken(Color color, double amount) => Mix(color, Color.FromRgb(0, 0, 0), amount);

    public static double Luminance(Color color)
        => (0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B));

    private static double Linear(byte channel)
    {
        var v = channel / 255.0;
        return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    public static Color ContrastText(Color background)
        => Luminance(background) > 0.42 ? Color.FromRgb(12, 12, 18) : Colors.White;

    public static (double H, double S, double L) ToHsl(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2.0;
        double h = 0, s = 0;
        var delta = max - min;
        if (delta > 1e-6)
        {
            s = delta / (1.0 - Math.Abs(2.0 * l - 1.0));
            if (max == r) h = 60.0 * (((g - b) / delta) % 6.0);
            else if (max == g) h = 60.0 * (((b - r) / delta) + 2.0);
            else h = 60.0 * (((r - g) / delta) + 4.0);
            if (h < 0) h += 360.0;
        }
        return (h, Math.Clamp(s, 0, 1), Math.Clamp(l, 0, 1));
    }

    public static Color FromHsl(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        var c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var m = l - c / 2.0;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
    }

    public static Color ShiftHue(Color color, double degrees, double? saturation = null, double? lightness = null)
    {
        var (h, s, l) = ToHsl(color);
        return FromHsl(h + degrees, saturation ?? s, lightness ?? l);
    }

    private static byte ToByte(double value)
        => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255.0);
}
