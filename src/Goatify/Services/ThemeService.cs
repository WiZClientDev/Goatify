using System.Windows;
using System.Windows.Media;
using Goatify.Infrastructure;
using Goatify.Models;

namespace Goatify.Services;

public sealed record StylePackDefinition(
    string Id,
    string Name,
    string Description,
    string AccentHex,
    string SecondaryHex,
    string TertiaryHex,
    string CanvasHex,
    string CanvasEndHex,
    string SurfaceHex,
    string RaisedHex,
    string TextHex,
    string MutedHex,
    double GlowStrength,
    double GlassBias,
    double BorderAlpha,
    string DisplayWeight,
    double PaneRadius,
    double HeroRadius,
    double CardRadius,
    double ControlRadius);

/// <summary>
/// Applies the selected Goatify style pack ("Breezy Glass Stage") and every customization axis
/// (glass, radius, density, background, fonts, accent, ambient art color) to application-wide
/// DynamicResource brushes and metrics. Everything applies live when settings change.
/// </summary>
public sealed class ThemeService
{
    public static readonly IReadOnlyList<StylePackDefinition> Packs = new List<StylePackDefinition>
    {
        new("breeze", "Breeze Glass", "KDE Breeze blue · crisp frosted desktop",
            "#3DAEE9", "#00D8A0", "#A3D4FA", "#0B1420", "#0E1A28", "#18232E", "#2A2E32",
            "#FCFCFC", "#A1A9B1", 0.52, 0.00, 0.16, "SemiBold", 24, 28, 18, 10),
        new("adwaita", "Adwaita Frost", "GNOME calm · boxed lists, soft blue",
            "#3584E4", "#62A0EA", "#99C1F1", "#241F31", "#2A2439", "#3D3846", "#4B4554",
            "#F6F5F4", "#DEDDDA", 0.16, 0.12, 0.15, "SemiBold", 16, 20, 14, 8),
        new("hyprland", "Hyprland Aurora", "Compositor energy · neon gradient glass",
            "#33CCFF", "#00FF99", "#B18CFF", "#0F0C1A", "#17102A", "#1A1630", "#292147",
            "#F5F1FF", "#B9B1D6", 0.90, -0.14, 0.20, "SemiBold", 28, 28, 20, 12),
        new("quartz", "Liquid Quartz", "Prismatic rim · airy concentric glass",
            "#8FD3FF", "#B7A6FF", "#FFD3E8", "#0A0C10", "#0D1017", "#151A21", "#252C35",
            "#F5F9FF", "#A7B0BC", 0.55, -0.04, 0.24, "Light", 32, 30, 22, 14),
        new("retro", "Retro Terminal", "Phosphor CRT deck · scanlines & brackets",
            "#33FF9A", "#00E5FF", "#FFB000", "#070B0A", "#0A120F", "#0F1A17", "#162621",
            "#D7FFE9", "#80A99A", 0.42, 0.12, 0.32, "SemiBold", 8, 10, 8, 4)
    };

    private readonly SettingsService _settings;
    private ImageSource? _currentArt;
    private Color _accent = Color.FromRgb(0x3D, 0xAE, 0xE9);
    private Color _secondary = Color.FromRgb(0x00, 0xD8, 0xA0);
    private Color _ambient = Color.FromRgb(0x3D, 0xAE, 0x99);
    private Color _ambientSecondary = Color.FromRgb(0x00, 0xD8, 0xA0);
    private StylePackDefinition _pack = Packs[0];

    public ThemeService(SettingsService settings)
    {
        _settings = settings;
        _settings.Changed += (_, _) => RunOnUi(ApplyFromSettings);
        ApplyFromSettings();
    }

    public event EventHandler? ThemeChanged;

    public StylePackDefinition CurrentPack => _pack;
    public string CurrentPackId => _pack.Id;
    public string CurrentPackName => _pack.Name;
    public Color AccentColor => _accent;
    public Color SecondaryColor => _secondary;
    public bool IsRetro => _pack.Id == "retro";
    public bool IsHyprland => _pack.Id == "hyprland";
    public bool IsQuartz => _pack.Id == "quartz";
    public bool IsAdwaita => _pack.Id == "adwaita";
    public bool IsBreeze => _pack.Id == "breeze";
    public bool ShowGrain => _settings.Settings.ShowGrain && !_settings.Settings.ReduceEffects;
    public string BackgroundStyle => _settings.Settings.BackgroundStyle;
    public bool ShowAurora => !string.Equals(_settings.Settings.BackgroundStyle, "solid", StringComparison.OrdinalIgnoreCase);
    public bool ShowEqualizer => _settings.Settings.ShowEqualizer;
    public bool VinylSleeve => _settings.Settings.VinylSleeve;
    public bool SidebarCompact => string.Equals(_settings.Settings.SidebarMode, "compact", StringComparison.OrdinalIgnoreCase);
    public string PlayerLayout => _settings.Settings.PlayerLayout;
    public bool ReducedMotion => _settings.Settings.ReducedMotion;

    /// <summary>Re-reads style settings and applies the complete palette, materials and metrics.</summary>
    public void ApplyFromSettings()
    {
        if (Application.Current == null) return;

        var s = _settings.Settings;
        _pack = Packs.FirstOrDefault(p => string.Equals(p.Id, s.StylePack, StringComparison.OrdinalIgnoreCase)) ?? Packs[0];

        var packAccent = ColorUtils.FromHex(_pack.AccentHex, "#3DAEE9");
        var packSecondary = ColorUtils.FromHex(_pack.SecondaryHex, "#00D8A0");
        var tertiary = ColorUtils.FromHex(_pack.TertiaryHex, "#FFD3E8");
        var canvas = ColorUtils.FromHex(_pack.CanvasHex, "#0B1420");
        var canvasEnd = ColorUtils.FromHex(_pack.CanvasEndHex, "#0E1A28");
        var surface = ColorUtils.FromHex(_pack.SurfaceHex, "#18232E");
        var raised = ColorUtils.FromHex(_pack.RaisedHex, "#2A2E32");
        var text = ColorUtils.FromHex(_pack.TextHex, "#FCFCFC");
        var muted = ColorUtils.FromHex(_pack.MutedHex, "#A1A9B1");

        var customAccent = s.UseCustomAccent && ColorUtils.IsValidHex(s.AccentHex);
        _accent = customAccent ? ColorUtils.FromHex(s.AccentHex, packAccent) : packAccent;
        if (customAccent)
        {
            _secondary = ColorUtils.IsValidHex(s.AccentSecondaryHex)
                ? ColorUtils.FromHex(s.AccentSecondaryHex, packSecondary)
                : ColorUtils.ShiftHue(_accent, 38, Math.Clamp(ColorUtils.ToHsl(_accent).S * 0.95, 0.55, 0.85), 0.62);
        }
        else
        {
            _secondary = packSecondary;
        }

        var effects = !s.ReduceEffects;
        var frost = Math.Clamp(s.GlassBlur / 48.0, 0, 1);
        var glassA = Math.Clamp(s.GlassOpacity + _pack.GlassBias, 0.28, 0.94);
        if (!effects) glassA = Math.Clamp(glassA + 0.12, 0.4, 0.96);
        var cardA = Math.Clamp(glassA + 0.17 + (_pack.Id == "adwaita" ? 0.10 : 0), 0.50, 0.96);

        var radiusScale = Math.Clamp(s.CornerScale, 0.5, 1.6);
        var compact = s.Density == "compact";
        var spacious = s.Density == "spacious";

        // Stage
        var bgTop = ColorUtils.Darken(canvas, 0.08);
        var bgBottom = ColorUtils.Mix(canvas, canvasEnd, 0.6);
        var windowGradient = MakeLinearGradient(bgTop, canvas, bgBottom);
        SetBrush("WindowBackgroundBrush", windowGradient);
        SetBrush("WindowSolidBrush", new SolidColorBrush(canvas));
        SetBrush("StageSolidBrush", new SolidColorBrush(SolidStageColor(canvas, s.BackgroundStyle)));
        SetBrush("StageOverlayBrush", MakeStageOverlay(windowGradient, _accent, _secondary));

        // Typography
        var fontChoice = (s.FontChoice ?? "segoe-variable").ToLowerInvariant();
        var bodyFont = fontChoice switch
        {
            "segoe" => "Segoe UI",
            "bahnschrift" => "Bahnschrift, Segoe UI",
            "cascadia" => "Cascadia Code, Consolas, Segoe UI",
            _ => "Segoe UI Variable Text, Segoe UI"
        };
        var displayFont = fontChoice switch
        {
            "segoe" => "Segoe UI",
            "bahnschrift" => "Bahnschrift, Segoe UI",
            "cascadia" => "Cascadia Code, Consolas, Segoe UI",
            _ => _pack.Id == "retro" ? "Cascadia Code, Consolas, Segoe UI" : "Segoe UI Variable Display, Segoe UI"
        };
        SetResource("TextFont", new FontFamily(bodyFont));
        SetResource("DisplayFont", new FontFamily(displayFont));
        SetResource("MonoFont", new FontFamily("Cascadia Code, Consolas, Bahnschrift"));

        // Core brushes
        SetBrush("SidebarBrush", MakeGlass(surface, canvas, glassA, raised, _accent));
        SetBrush("GlassChromeBrush", MakeGlass(surface, canvas, glassA, raised, _accent));
        SetBrush("GlassBrush", MakeGlass(surface, canvas, glassA, raised, _accent));
        SetBrush("GlassStrongBrush", MakeGlass(surface, canvas, Math.Clamp(glassA + 0.16, 0, 0.97), raised, _accent));
        SetBrush("GlassCardBrush", MakeGlass(surface, canvas, cardA, raised, _accent));
        SetBrush("GlassDeepBrush", MakeGlass(ColorUtils.Darken(surface, 0.2), ColorUtils.Darken(canvas, 0.15),
            Math.Clamp(glassA + 0.25, 0, 0.98), raised, _accent));
        SetBrush("SurfaceBrush", MakeGlass(surface, canvas, cardA, raised, _accent));
        SetBrush("SurfaceElevatedBrush", MakeGlass(ColorUtils.Lighten(surface, 0.04), surface, Math.Clamp(cardA + 0.08, 0, 0.97), raised, _accent));
        SetResource("SurfaceHoverBrush", Solid(WithA(ColorUtils.Mix(raised, _accent, 0.08), Math.Clamp(glassA + 0.2, 0.3, 0.95))));
        SetResource("SurfaceStrongBrush", Solid(WithA(ColorUtils.Mix(raised, _accent, 0.05), Math.Clamp(glassA + 0.28, 0.35, 0.97))));
        SetResource("SurfaceSunkenBrush", Solid(WithA(ColorUtils.Darken(canvas, 0.12), Math.Clamp(glassA + 0.28, 0.45, 0.97))));
        SetResource("SurfaceBorderBrush", Solid(WithA(Colors.White, 38)));
        SetResource("BorderBrush", Solid(WithA(Colors.White, _pack.Id == "retro" ? 34 : 26)));
        SetResource("BorderStrongBrush", Solid(WithA(Colors.White, 54)));
        SetResource("ScrimBrush", new SolidColorBrush(Color.FromArgb(0xB8, 0, 0, 0)));
        SetResource("ScrollThumbBrush", Solid(WithA(Colors.White, 60)));

        // Text
        SetResource("TextPrimaryBrush", Solid(text));
        SetResource("TextSecondaryBrush", Solid(ColorUtils.Mix(muted, text, 0.22)));
        SetResource("TextTertiaryBrush", Solid(ColorUtils.Darken(muted, 0.18)));
        SetResource("TextDisabledBrush", Solid(ColorUtils.Darken(muted, 0.36)));

        // Accent family
        var accentText = ColorUtils.ContrastText(_accent);
        SetResource("AccentBrush", Solid(_accent));
        SetResource("AccentHoverBrush", Solid(ColorUtils.Lighten(_accent, 0.12)));
        SetResource("AccentPressedBrush", Solid(ColorUtils.Darken(_accent, 0.14)));
        SetResource("AccentSoftBrush", Solid(WithA(_accent, glassA * 255 * 0.36 + 30)));
        SetResource("AccentSoftHoverBrush", Solid(WithA(_accent, 0x54)));
        SetResource("AccentTextBrush", Solid(accentText));
        SetResource("OnAccentBrush", Solid(accentText));
        SetResource("SecondaryAccentBrush", Solid(_secondary));
        SetResource("SecondarySoftBrush", Solid(WithA(_secondary, 0x38)));
        SetResource("AccentGradientBrush", MakeLinearGradient(ColorUtils.Lighten(_accent, 0.16), _accent));
        SetResource("HeroGradientBrush", _pack.Id is "hyprland" or "quartz"
            ? MakeLinearGradient(_accent, _secondary, _accent == _secondary ? tertiary : tertiary)
            : MakeLinearGradient(_accent, _secondary));
        SetResource("SecondaryGradientBrush", MakeLinearGradient(_accent, _secondary));

        // Status colors
        SetResource("DangerBrush", Solid(ColorUtils.FromHex("#FF3864", "#FF5C73")));
        SetResource("DangerSoftBrush", Solid(WithA(ColorUtils.FromHex("#FF3864", "#FF5C73"), 0x30)));
        SetResource("SuccessBrush", Solid(_pack.Id == "retro" ? _accent : ColorUtils.FromHex("#2EC27E", "#3DDC97")));
        SetResource("SuccessSoftBrush", Solid(WithA(_pack.Id == "retro" ? _accent : ColorUtils.FromHex("#2EC27E", "#3DDC97"), 0x30)));
        SetResource("WarningBrush", Solid(ColorUtils.FromHex("#FFB000", "#FFC857")));

        // Specular edges, glass rims and glows
        SetBrush("SpecularBrush", new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(WithA(Colors.White, (byte)(effects ? 54 : 26)), 0),
                new(WithA(Colors.White, (byte)(effects ? 10 : 4)), 0.42),
                new(WithA(Colors.White, 0), 1)
            }
        });
        SetBrush("SpecularEdgeBrush", MakeEdgeBrush(_pack, _accent, _secondary, tertiary, effects));
        SetBrush("AccentEdgeBrush", MakeAccentEdge(_accent, _secondary, _pack.Id));
        SetBrush("GlowBrush", MakeRadial(WithA(_accent, (byte)Math.Clamp(_pack.GlowStrength * 150, 0, 150)), 0.5));
        SetBrush("AccentGlowBrush", MakeRadial(WithA(_accent, (byte)(effects ? 110 : 30)), 0.5));
        SetResource("RetroLineBrush", Solid(WithA(_accent, 0x4D)));
        SetBrush("ScanlineBrush", MakeScanlines(WithA(_accent, 0x22)));

        // Radii
        SetResource("CornerPane", new CornerRadius(Round(_pack.PaneRadius * radiusScale)));
        SetResource("CornerHero", new CornerRadius(Round(_pack.HeroRadius * radiusScale)));
        SetResource("CornerCard", new CornerRadius(Round(_pack.CardRadius * radiusScale)));
        SetResource("CornerControl", new CornerRadius(Round(_pack.ControlRadius * radiusScale)));
        SetResource("CornerSmall", new CornerRadius(Round(Math.Max(4, _pack.ControlRadius * radiusScale * 0.7))));
        SetResource("CornerPill", new CornerRadius(999));
        SetResource("ArtRadius", new CornerRadius(Round(Math.Max(5, 8 * radiusScale))));

        // Density metrics
        SetResource("NavRowHeight", compact ? 34.0 : spacious ? 46.0 : 38.0);
        SetResource("CardPadding", new Thickness(compact ? 16 : spacious ? 24 : 20));
        SetResource("PanelGap", compact ? 8.0 : spacious ? 16.0 : 12.0);
        SetResource("RowHeight", compact ? 42.0 : spacious ? 58.0 : 50.0);

        // Ambient palette
        ApplyAmbientCore();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Updates the ambient glow colors from album art, or resets them to the theme accent.</summary>
    public void ApplyAmbient(ImageSource? art)
    {
        _currentArt = art;
        RunOnUi(ApplyAmbientCore);
    }

    public void ResetAmbient() => ApplyAmbient(null);

    private void ApplyAmbientCore()
    {
        if (Application.Current == null) return;

        var s = _settings.Settings;
        Color primary, secondary;
        if (s.MatchAlbumColors && _currentArt != null)
        {
            (primary, secondary) = ColorExtractor.Extract(_currentArt, _accent, _secondary);
            primary = ColorUtils.Mix(primary, _accent, 0.18);
            secondary = ColorUtils.Mix(secondary, _secondary, 0.18);
        }
        else
        {
            primary = _accent;
            secondary = _secondary;
        }

        var sat = _pack.Id == "adwaita" ? 0.72 : _pack.Id == "hyprland" ? 1.0 : 0.95;
        _ambient = Desaturate(primary, 0.30 * (1 - sat) + 0.12);
        _ambientSecondary = Desaturate(secondary, 0.30 * (1 - sat) + 0.12);
        var glow = _pack.GlowStrength;
        var g = (int)Math.Clamp(70 + glow * 95, 0, 180);

        SetResource("AmbientBrush", Solid(_ambient));
        SetResource("AmbientSecondaryBrush", Solid(_ambientSecondary));
        SetResource("AmbientSoftBrush", Solid(WithA(_ambient, 0x4A)));
        SetBrush("AmbientGlowBrush", MakeRadial(WithA(_ambient, g), 0.45));
        SetBrush("AmbientGradientBrush", MakeLinearGradient(_ambient, _ambientSecondary));
        SetBrush("AmbientGradientSoftBrush", MakeLinearGradient(WithA(_ambient, 0x5E), WithA(_ambientSecondary, 0x12)));
        SetBrush("AuroraA", MakeRadial(WithA(MixColor(_ambient, _accent, 0.35), Math.Clamp(g + 30, 0, 210)), 0.48));
        SetBrush("AuroraB", MakeRadial(WithA(MixColor(_ambientSecondary, _secondary, 0.30), Math.Clamp(g, 0, 195)), 0.48));
        var auroraC = MixColor(_ambient, Colors.White, 0.22);
        SetBrush("AuroraC", MakeRadial(WithA(auroraC, Math.Clamp(g - 40, 0, 150)), 0.5));
    }

    // ---------------------------------------------------------------------
    // Brush factories
    // ---------------------------------------------------------------------

    private static Color SolidStageColor(Color canvas, string style)
    {
        if (string.Equals(style, "mesh", StringComparison.OrdinalIgnoreCase))
            return ColorUtils.Lighten(canvas, 0.04);
        if (string.Equals(style, "solid", StringComparison.OrdinalIgnoreCase))
            return canvas;
        return ColorUtils.Darken(canvas, 0.06);
    }

    private static LinearGradientBrush MakeStageOverlay(LinearGradientBrush window, Color accent, Color secondary)
        => window;

    private static LinearGradientBrush MakeGlass(Color surface, Color canvas, double alpha, Color raised, Color accent)
    {
        var top = WithA(ColorUtils.Mix(ColorUtils.Lighten(surface, 0.10), accent, 0.05), (byte)Math.Clamp(alpha * 255 * 0.94, 0, 255));
        var bottom = WithA(ColorUtils.Mix(surface, canvas, 0.38), (byte)Math.Clamp(alpha * 255, 0, 255));
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0.9, 1),
            GradientStops = new GradientStopCollection
            {
                new(top, 0),
                new(bottom, 1)
            }
        };
    }

    private static Brush MakeEdgeBrush(StylePackDefinition pack, Color accent, Color secondary, Color tertiary, bool effects)
    {
        if (pack.Id == "adwaita")
        {
            return new SolidColorBrush(WithA(Colors.White, 36));
        }
        if (pack.Id == "retro")
        {
            return new SolidColorBrush(WithA(accent, (byte)(effects ? 84 : 46)));
        }
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        if (pack.Id == "hyprland")
        {
            brush.GradientStops.Add(new GradientStop(WithA(Colors.White, 70), 0));
            brush.GradientStops.Add(new GradientStop(WithA(accent, 150), 0.35));
            brush.GradientStops.Add(new GradientStop(WithA(secondary, 130), 0.72));
            brush.GradientStops.Add(new GradientStop(WithA(tertiary, 100), 1));
        }
        else if (pack.Id == "quartz")
        {
            brush.GradientStops.Add(new GradientStop(WithA(Colors.White, 160), 0));
            brush.GradientStops.Add(new GradientStop(WithA(Colors.White, 26), 0.35));
            brush.GradientStops.Add(new GradientStop(WithA(secondary, 96), 0.72));
            brush.GradientStops.Add(new GradientStop(WithA(tertiary, 130), 1));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(WithA(Colors.White, 84), 0));
            brush.GradientStops.Add(new GradientStop(WithA(Colors.White, 22), 0.5));
            brush.GradientStops.Add(new GradientStop(WithA(accent, 58), 1));
        }
        return brush;
    }

    private static Brush MakeAccentEdge(Color accent, Color secondary, string packId)
    {
        if (packId == "adwaita") return new SolidColorBrush(accent);
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops = new GradientStopCollection
            {
                new(accent, 0),
                new(secondary, 1)
            }
        };
    }

    private static Brush MakeScanlines(Color line)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 4, 4))));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(line), null, new RectangleGeometry(new Rect(0, 0, 4, 1))));
        var drawing = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 4, 4),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        drawing.Freeze();
        return drawing;
    }

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color WithA(Color color, double alpha) => Color.FromArgb((byte)Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);

    private static Color MixColor(Color a, Color b, double t) => ColorUtils.Mix(a, b, t);

    private static Color Desaturate(Color color, double amount)
    {
        var hsl = ColorUtils.ToHsl(color);
        return ColorUtils.FromHsl(hsl.H, Math.Clamp(hsl.S * (1 - amount), 0, 1), Math.Clamp(hsl.L, 0, 1));
    }

    private static LinearGradientBrush MakeLinearGradient(Color from, Color to, Color? endColor = null)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops = new GradientStopCollection()
        };
        if (endColor.HasValue)
        {
            brush.GradientStops.Add(new GradientStop(from, 0));
            brush.GradientStops.Add(new GradientStop(to, 0.52));
            brush.GradientStops.Add(new GradientStop(endColor.Value, 1));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(from, 0));
            brush.GradientStops.Add(new GradientStop(to, 1));
        }
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush MakeRadial(Color color, double mid)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            GradientStops = new GradientStopCollection
            {
                new(color, 0),
                new(WithA(color, (byte)(color.A * 0.42)), Math.Clamp(mid, 0.05, 0.9)),
                new(WithA(color, 0), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static double Round(double value) => Math.Round(value * 2) / 2;

    private static void SetResource(string key, object value)
    {
        if (Application.Current == null) return;
        Application.Current.Resources[key] = value;
    }

    private static void SetBrush(string key, Brush brush)
    {
        if (brush.CanFreeze && !brush.IsFrozen) brush.Freeze();
        SetResource(key, brush);
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            action();
            return;
        }
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}
