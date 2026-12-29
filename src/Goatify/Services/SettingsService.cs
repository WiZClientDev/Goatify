using System.IO;
using System.Text.Json;
using Goatify.Infrastructure;
using Goatify.Models;

namespace Goatify.Services;

/// <summary>Loads and saves user preferences as JSON with atomic writes.</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly object _gate = new();
    private readonly string _settingsPath;

    public SettingsService(string? dataDirectory = null)
    {
        DataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Goatify");
        Directory.CreateDirectory(DataDirectory);
        ArtworkCacheDirectory = Path.Combine(DataDirectory, "artcache");
        Directory.CreateDirectory(ArtworkCacheDirectory);
        _settingsPath = Path.Combine(DataDirectory, "settings.json");
        Settings = new AppSettings();
        Load();
    }

    public string DataDirectory { get; }
    public string ArtworkCacheDirectory { get; }
    public AppSettings Settings { get; private set; }

    /// <summary>Raised after settings were changed through <see cref="Update"/>.</summary>
    public event EventHandler? Changed;

    public void Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    Settings = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Could not read settings.json; using defaults.", ex);
            try
            {
                File.Copy(_settingsPath, _settingsPath + ".broken", true);
            }
            catch
            {
                // Ignore backup failure.
            }
            Settings = new AppSettings();
        }

        Settings.WidgetPositions ??= new Dictionary<string, WidgetPosition>();
        if (string.IsNullOrWhiteSpace(Settings.StylePack)) Settings.StylePack = "breeze";
        if (string.IsNullOrWhiteSpace(Settings.WheelStyle)) Settings.WheelStyle = "wheel";
        if (string.IsNullOrWhiteSpace(Settings.Density)) Settings.Density = "comfortable";
        if (string.IsNullOrWhiteSpace(Settings.BackgroundStyle)) Settings.BackgroundStyle = "aurora";
        if (string.IsNullOrWhiteSpace(Settings.SidebarMode)) Settings.SidebarMode = "expanded";
        if (string.IsNullOrWhiteSpace(Settings.PlayerLayout)) Settings.PlayerLayout = "floating";
        if (string.IsNullOrWhiteSpace(Settings.FontChoice)) Settings.FontChoice = "segoe-variable";
        if (string.IsNullOrWhiteSpace(Settings.EngineDeviceName) ||
            string.Equals(Settings.EngineDeviceName.Trim(), "Goatify", StringComparison.OrdinalIgnoreCase))
        {
            Settings.EngineDeviceName = AppSettings.DefaultDeviceName();
        }
        if (Settings.AudioQualityKbps is not (96 or 160 or 320)) Settings.AudioQualityKbps = 160;
        Settings.GlassOpacity = Math.Clamp(Settings.GlassOpacity, 0.35, 0.92);
        Settings.GlassBlur = Math.Clamp(Settings.GlassBlur, 0, 48);
        Settings.CornerScale = Math.Clamp(Settings.CornerScale, 0.5, 1.5);
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                var json = JsonSerializer.Serialize(Settings, JsonOptions);
                var temp = _settingsPath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _settingsPath, true);
            }
            catch (Exception ex)
            {
                Log.Error("Could not save settings.json", ex);
            }
        }
    }

    /// <summary>Mutates settings, saves them, and notifies listeners.</summary>
    public void Update(Action<AppSettings> mutate)
    {
        mutate(Settings);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
