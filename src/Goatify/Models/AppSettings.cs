namespace Goatify.Models;

/// <summary>User preferences saved to %LOCALAPPDATA%\Goatify\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>Default Connect device name, unique per PC so two Goatify installs never collide.</summary>
    public static string DefaultDeviceName()
    {
        var pc = Environment.MachineName;
        return string.IsNullOrWhiteSpace(pc) ? "Goatify" : $"Goatify – {pc.Trim()}";
    }

    // Appearance — style pack plus independent mix-and-match axes
    public string StylePack { get; set; } = "breeze";            // breeze | adwaita | hyprland | quartz | retro
    public string AccentHex { get; set; } = "#3DAEE9";
    public string AccentSecondaryHex { get; set; } = "#00D8A0";
    public bool UseCustomAccent { get; set; }
    public bool MatchAlbumColors { get; set; } = true;
    public double GlassOpacity { get; set; } = 0.62;             // 0.35 – 0.92
    public int GlassBlur { get; set; } = 28;                     // 0 – 48 (visual frost strength)
    public double CornerScale { get; set; } = 1.0;               // 0.5 – 1.5
    public string Density { get; set; } = "comfortable";         // compact | comfortable | spacious
    public string BackgroundStyle { get; set; } = "aurora";      // aurora | mesh | solid
    public bool ShowGrain { get; set; } = true;
    public string SidebarMode { get; set; } = "expanded";        // expanded | compact
    public string PlayerLayout { get; set; } = "floating";       // floating | islands | docked
    public bool ShowEqualizer { get; set; } = true;
    public bool VinylSleeve { get; set; }
    public string FontChoice { get; set; } = "segoe-variable";   // segoe-variable | segoe | bahnschrift | cascadia
    public bool ReduceEffects { get; set; }
    public bool ReducedMotion { get; set; }

    // Desktop widgets
    public bool ShowControlWheel { get; set; } = true;
    public bool ShowMiniPill { get; set; }
    public bool ShowCompactBar { get; set; }
    public bool ShowAlbumCard { get; set; }
    public string WheelStyle { get; set; } = "wheel";           // wheel | orb | ring | deck
    public bool WheelHoverExpand { get; set; }
    public bool WheelLargeTargets { get; set; }
    public bool WheelFirstHintShown { get; set; }
    public bool WidgetsLocked { get; set; }
    public bool WidgetsTopmost { get; set; } = true;
    public bool ShowWidgetProgress { get; set; } = true;
    public Dictionary<string, WidgetPosition> WidgetPositions { get; set; } = new();

    // Spotify library login: Client ID of the user's own free Spotify app (not a secret).
    public string SpotifyClientId { get; set; } = "";

    // Embedded playback engine
    public int AudioQualityKbps { get; set; } = 160;             // 96 | 160 | 320
    public bool AudioNormalization { get; set; } = true;
    public string EngineDeviceName { get; set; } = DefaultDeviceName();

    // Behaviour
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimized { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool UseGlobalHotkeys { get; set; } = true;
    public bool FirstTrayHintShown { get; set; }
}

public sealed class WidgetPosition
{
    public double Left { get; set; }
    public double Top { get; set; }
}
