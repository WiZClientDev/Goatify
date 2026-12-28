using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services;

namespace Goatify.ViewModels;

/// <summary>One selectable style pack card in Settings.</summary>
public sealed class StylePackOption : ObservableObject
{
    private bool _isSelected;

    public StylePackOption(
        string id,
        string name,
        string tagline,
        string description,
        string topHex,
        string bottomHex,
        string accentHex,
        string secondaryHex,
        bool isSelected)
    {
        Id = id;
        Name = name;
        Tagline = tagline;
        Description = description;
        AccentHex = accentHex;
        SecondaryHex = secondaryHex;
        PreviewBrush = MakePreview(topHex, accentHex, bottomHex);
        AccentBrush = MakeSolid(accentHex);
        SecondaryBrush = MakeSolid(secondaryHex);
        _isSelected = isSelected;
    }

    public string Id { get; }
    public string Name { get; }
    public string Tagline { get; }
    public string Description { get; }
    public string AccentHex { get; }
    public string SecondaryHex { get; }
    public Brush PreviewBrush { get; }
    public Brush AccentBrush { get; }
    public Brush SecondaryBrush { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private static LinearGradientBrush MakePreview(string topHex, string accentHex, string bottomHex)
    {
        var top = ColorUtils.FromHex(topHex, "#0B1420");
        var bottom = ColorUtils.FromHex(bottomHex, "#18232E");
        var accent = ColorUtils.FromHex(accentHex, "#3DAEE9");
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops = new GradientStopCollection
            {
                new(ColorUtils.Mix(top, accent, 0.22), 0),
                new(top, 0.42),
                new(bottom, 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush MakeSolid(string hex)
    {
        var brush = new SolidColorBrush(ColorUtils.FromHex(hex, "#3DAEE9"));
        brush.Freeze();
        return brush;
    }
}

/// <summary>One selectable accent color swatch.</summary>
public sealed class AccentPreset : ObservableObject
{
    private bool _isSelected;

    public AccentPreset(string hex, string name)
    {
        Hex = hex;
        Name = name;
        var color = ColorUtils.FromHex(hex, "#3DAEE9");
        Brush = Freeze(new SolidColorBrush(color));
        CheckBrush = Freeze(new SolidColorBrush(ColorUtils.ContrastText(color)));
    }

    public string Hex { get; }
    public string Name { get; }
    public Brush Brush { get; }
    public Brush CheckBrush { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>A single option inside a segmented choice group.</summary>
public sealed class ChoiceOption : ObservableObject
{
    private bool _isSelected;

    public ChoiceOption(string group, string value, string label)
    {
        Group = group;
        Value = value;
        Label = label;
    }

    public string Group { get; }
    public string Value { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Backs the Settings screen: login, style packs, mix-and-match material, wheel, engine and behaviour.</summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private const string DashboardUrl = "https://developer.spotify.com/dashboard";

    private readonly AppServices _services;
    private readonly SettingsService _settings;
    private readonly SemaphoreSlim _profileGate = new(1, 1);
    private readonly DispatcherTimer _memoryTimer;

    private string _clientIdInput;
    private string _customAccentHex = "";
    private string _customSecondaryHex = "";
    private string _accentError = "";
    private string _statusMessage = "";
    private bool _statusIsError;
    private bool _isConnecting;
    private bool _isDisconnecting;
    private bool _isConnected;
    private UserProfile? _profile;
    private string _memoryUsageText = "";
    private bool _redirectCopied;
    private int _copyGeneration;
    private bool _disposed;

    public SettingsViewModel(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _settings = services.Settings;

        _clientIdInput = _settings.Settings.SpotifyClientId ?? "";
        _isConnected = services.IsDemoMode || services.Auth.IsAuthenticated;
        if (services.IsDemoMode) _profile = DemoData.Profile;

        StylePacks = BuildStylePacks();
        AccentPresets = BuildAccentPresets();
        SecondaryAccentPresets = BuildSecondaryAccentPresets();

        DensityOptions = BuildChoices("density", ("compact", "Compact"), ("comfortable", "Comfortable"), ("spacious", "Spacious"));
        BackgroundOptions = BuildChoices("background", ("aurora", "Aurora"), ("mesh", "Mesh"), ("solid", "Solid"));
        SidebarOptions = BuildChoices("sidebar", ("expanded", "Expanded"), ("compact", "Compact"));
        PlayerLayoutOptions = BuildChoices("player", ("floating", "Floating"), ("islands", "Islands"), ("docked", "Docked"));
        FontOptions = BuildChoices("font",
            ("segoe-variable", "Segoe UI Variable"),
            ("segoe", "Segoe UI"),
            ("bahnschrift", "Bahnschrift"),
            ("cascadia", "Cascadia Code"));
        WheelStyleOptions = BuildChoices("wheel",
            ("wheel", "Wheel"),
            ("orb", "Orb Dial"),
            ("ring", "Command Ring"),
            ("deck", "Mini Deck"));
        QualityOptions = BuildChoices("quality",
            ("96", "96 kbps"),
            ("160", "160 kbps"),
            ("320", "320 kbps"));

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => CanDisconnect);
        CopyRedirectCommand = new RelayCommand(CopyRedirect);
        OpenDashboardCommand = new RelayCommand(OpenDashboard);
        SelectStylePackCommand = new RelayCommand<string>(SelectStylePack);
        PresetAccentCommand = new RelayCommand<string>(PresetAccent);
        PresetSecondaryAccentCommand = new RelayCommand<string>(PresetSecondaryAccent);
        ApplyCustomAccentCommand = new RelayCommand(ApplyCustomAccent);
        UseThemeAccentCommand = new RelayCommand(UseThemeAccent);
        SelectChoiceCommand = new RelayCommand<ChoiceOption>(SelectChoice);
        OpenDataFolderCommand = new RelayCommand(() => OpenFolder(_settings.DataDirectory));
        OpenLogsFolderCommand = new RelayCommand(() => OpenFolder(Path.Combine(_settings.DataDirectory, "logs")));

        _memoryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _memoryTimer.Tick += (_, _) => UpdateMemoryUsage();

        _settings.Changed += OnSettingsChanged;
        _services.Auth.AuthStateChanged += OnAuthStateChanged;

        UpdateDerivedFromSettings();
    }

    // ------------------------------------------------------------------
    // Collections and commands
    // ------------------------------------------------------------------

    public IReadOnlyList<StylePackOption> StylePacks { get; }
    public IReadOnlyList<AccentPreset> AccentPresets { get; }
    public IReadOnlyList<AccentPreset> SecondaryAccentPresets { get; }
    public IReadOnlyList<ChoiceOption> DensityOptions { get; }
    public IReadOnlyList<ChoiceOption> BackgroundOptions { get; }
    public IReadOnlyList<ChoiceOption> SidebarOptions { get; }
    public IReadOnlyList<ChoiceOption> PlayerLayoutOptions { get; }
    public IReadOnlyList<ChoiceOption> FontOptions { get; }
    public IReadOnlyList<ChoiceOption> WheelStyleOptions { get; }
    public IReadOnlyList<ChoiceOption> QualityOptions { get; }

    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public RelayCommand CopyRedirectCommand { get; }
    public RelayCommand OpenDashboardCommand { get; }
    public RelayCommand<string> SelectStylePackCommand { get; }
    public RelayCommand<string> PresetAccentCommand { get; }
    public RelayCommand<string> PresetSecondaryAccentCommand { get; }
    public RelayCommand ApplyCustomAccentCommand { get; }
    public RelayCommand UseThemeAccentCommand { get; }
    public RelayCommand<ChoiceOption> SelectChoiceCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }

    // ------------------------------------------------------------------
    // Identity and demo state
    // ------------------------------------------------------------------

    public bool IsDemoMode => _services.IsDemoMode;
    public string RedirectUri => _services.Auth.RedirectUri;
    public string AboutVersionText => "Goatify 2.0.0";

    // ------------------------------------------------------------------
    // Spotify account
    // ------------------------------------------------------------------

    public string ClientIdInput
    {
        get => _clientIdInput;
        set
        {
            if (SetProperty(ref _clientIdInput, value ?? "")) OnPropertyChanged(nameof(ClientIdDisplay));
        }
    }

    public string ClientIdDisplay
    {
        get
        {
            if (IsDemoMode) return "Demo preview · no real Spotify app connected";
            var id = _settings.Settings.SpotifyClientId;
            if (string.IsNullOrWhiteSpace(id)) return "Not configured yet";
            id = id.Trim();
            return id.Length <= 10 ? id : $"{id[..4]}••••••{id[^4..]}";
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value)) RaiseConnectionProperties();
        }
    }

    public UserProfile? Profile
    {
        get => _profile;
        private set
        {
            _profile = value;
            OnPropertyChanged();
            RaiseConnectionProperties();
        }
    }

    public string ProfileName => Profile?.DisplayName ?? (IsConnected ? "Spotify listener" : "Not connected");

    public string ProfileInitial
    {
        get
        {
            var name = Profile?.DisplayName?.Trim();
            if (string.IsNullOrEmpty(name)) return "S";
            return char.ToUpperInvariant(name[0]).ToString();
        }
    }

    public bool IsPremium => Profile?.IsPremium ?? false;
    public string PlanBadge => Profile == null
        ? "Spotify account"
        : IsPremium
            ? (IsDemoMode ? "Premium · Demo" : "Premium")
            : string.IsNullOrWhiteSpace(Profile.Product) ? "Spotify account" : "Free account";
    public string AccountSourceText => IsDemoMode ? "Demo preview account" : "Connected · built-in engine ready";
    public bool HasCountry => !string.IsNullOrWhiteSpace(Profile?.Country);
    public string CountryText => HasCountry ? $"Account region · {Profile!.Country}" : "";
    public bool ShowFreeTierNote => IsConnected && !IsPremium && !IsDemoMode;

    public string StatusMessage => _statusMessage;
    public bool StatusIsError => _statusIsError;
    public bool HasStatus => !string.IsNullOrWhiteSpace(_statusMessage);

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value)) RaiseBusyProperties();
        }
    }

    public bool IsDisconnecting => _isDisconnecting;
    public bool IsBusy => _isConnecting || _isDisconnecting;
    public string ConnectButtonText => _isConnecting ? "Waiting for browser…" : "Connect Spotify";
    public bool CanConnect => !IsBusy && !IsDemoMode;
    public bool CanDisconnect => IsConnected && !IsBusy && !IsDemoMode;

    public string CopyRedirectLabel => _redirectCopied ? "Copied" : "Copy";

    public async Task OnViewLoadedAsync()
    {
        try
        {
            await InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Settings initialization failed", ex);
        }
        StartMemoryMonitor();
    }

    public void OnViewUnloaded() => StopMemoryMonitor();

    public async Task InitializeAsync()
    {
        if (_disposed) return;
        try
        {
            await _services.InitializationTask;
        }
        catch (Exception ex)
        {
            Log.Warn("Waiting for app initialization failed", ex);
        }
        if (_disposed) return;

        await RefreshConnectionStateAsync();

        if (string.IsNullOrWhiteSpace(_clientIdInput))
        {
            var saved = _services.Auth.ClientId ?? _settings.Settings.SpotifyClientId ?? "";
            if (!string.IsNullOrWhiteSpace(saved))
            {
                _clientIdInput = saved;
                OnPropertyChanged(nameof(ClientIdInput));
            }
        }
    }

    private async Task ConnectAsync()
    {
        if (IsBusy || IsDemoMode) return;

        var id = (ClientIdInput ?? "").Trim();
        if (id.Length == 0)
        {
            SetStatus("Enter your Spotify Client ID first. Step 1 shows how to get one for free.", true);
            return;
        }

        IsConnecting = true;
        SetStatus("Waiting for you to approve Goatify in your browser…", false);
        try
        {
            await _services.Auth.ConfigureClientIdAsync(id);
            if (!string.IsNullOrWhiteSpace(_services.Auth.LastError))
            {
                SetStatus(_services.Auth.LastError!, true);
                return;
            }

            ClientIdInput = _services.Auth.ClientId ?? id;
            var ok = await _services.Auth.ConnectAsync();
            if (!ok)
            {
                SetStatus(_services.Auth.LastError ?? "Spotify sign-in did not complete. Try again.", true);
                return;
            }

            await RefreshConnectionStateAsync();
            if (IsConnected)
            {
                SetStatus("Spotify is connected. Goatify can now search your library and stream through its built-in engine.", false);
            }
            else
            {
                SetStatus("Spotify sign-in finished, but the account is not ready. Try again.", true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify connect failed in Settings", ex);
            SetStatus("Spotify sign-in failed. Please try again.", true);
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private async Task DisconnectAsync()
    {
        if (IsBusy || IsDemoMode) return;

        _isDisconnecting = true;
        RaiseBusyProperties();
        try
        {
            await _services.Auth.DisconnectAsync();
            await RefreshConnectionStateAsync();
            SetStatus("Disconnected. The saved Spotify session was removed from this PC.", false);
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify disconnect failed", ex);
            SetStatus("Could not disconnect the Spotify account. Try again.", true);
        }
        finally
        {
            _isDisconnecting = false;
            RaiseBusyProperties();
        }
    }

    private async Task RefreshConnectionStateAsync()
    {
        await _profileGate.WaitAsync();
        try
        {
            if (_disposed) return;

            var demo = _services.IsDemoMode;
            var connected = demo || _services.Auth.IsAuthenticated;
            IsConnected = connected;

            if (!connected)
            {
                if (_profile != null) Profile = null;
                return;
            }

            if (demo)
            {
                if (!ReferenceEquals(_profile, DemoData.Profile)) Profile = DemoData.Profile;
                return;
            }

            try
            {
                var profile = await _services.Spotify.GetProfileAsync();
                if (profile != null)
                {
                    Profile = profile;
                }
                else if (_profile == null)
                {
                    Profile = new UserProfile { DisplayName = "Spotify listener" };
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Could not load Spotify profile for Settings", ex);
                if (_profile == null) Profile = new UserProfile { DisplayName = "Spotify listener" };
            }
        }
        finally
        {
            _profileGate.Release();
        }
    }

    private void OnAuthStateChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            _ = RefreshConnectionStateAsync();
        });
    }

    private void SetStatus(string message, bool isError)
    {
        _statusMessage = message ?? "";
        _statusIsError = isError;
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(StatusIsError));
        OnPropertyChanged(nameof(HasStatus));
    }

    private void RaiseConnectionProperties()
    {
        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(ProfileInitial));
        OnPropertyChanged(nameof(IsPremium));
        OnPropertyChanged(nameof(PlanBadge));
        OnPropertyChanged(nameof(AccountSourceText));
        OnPropertyChanged(nameof(HasCountry));
        OnPropertyChanged(nameof(CountryText));
        OnPropertyChanged(nameof(ShowFreeTierNote));
        OnPropertyChanged(nameof(ClientIdDisplay));
        OnPropertyChanged(nameof(CanDisconnect));
        RaiseBusyProperties();
    }

    private void RaiseBusyProperties()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsDisconnecting));
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanDisconnect));
        CommandManager.InvalidateRequerySuggested();
    }

    private void CopyRedirect()
    {
        try
        {
            Clipboard.SetText(RedirectUri);
            _redirectCopied = true;
            var generation = ++_copyGeneration;
            OnPropertyChanged(nameof(CopyRedirectLabel));
            _ = ResetCopyLabelAsync(generation);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not copy redirect URI to the clipboard", ex);
            SetStatus("Could not copy to the clipboard. Select the URI and press Ctrl+C.", true);
        }
    }

    private async Task ResetCopyLabelAsync(int generation)
    {
        try
        {
            await Task.Delay(1800);
        }
        catch
        {
            // Ignore cancellation.
        }
        RunOnUi(() =>
        {
            if (_disposed || generation != _copyGeneration) return;
            _redirectCopied = false;
            OnPropertyChanged(nameof(CopyRedirectLabel));
        });
    }

    private void OpenDashboard()
    {
        try
        {
            Process.Start(new ProcessStartInfo(DashboardUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Could not open the Spotify developer dashboard", ex);
            SetStatus("Could not open your browser. Visit developer.spotify.com/dashboard manually.", true);
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open folder: {path}", ex);
            SetStatus("Could not open that folder.", true);
        }
    }

    // ------------------------------------------------------------------
    // Style packs / palette
    // ------------------------------------------------------------------

    public bool UseCustomAccent => _settings.Settings.UseCustomAccent;
    public string SelectedPackName => CurrentPack().Name;

    public string AccentModeText
    {
        get
        {
            var s = _settings.Settings;
            if (s.UseCustomAccent && ColorUtils.IsValidHex(s.AccentHex) && ColorUtils.IsValidHex(s.AccentSecondaryHex))
                return $"Custom · {NormalizeHex(s.AccentHex)} → {NormalizeHex(s.AccentSecondaryHex)}";
            var pack = CurrentPack();
            return $"{pack.Name} palette · {NormalizeHex(pack.AccentHex)} → {NormalizeHex(pack.SecondaryHex)}";
        }
    }

    public string CustomAccentHex
    {
        get => _customAccentHex;
        set
        {
            if (_customAccentHex == value) return;
            _customAccentHex = value ?? "";
            OnPropertyChanged();
            ClearAccentError();
        }
    }

    public string CustomSecondaryHex
    {
        get => _customSecondaryHex;
        set
        {
            if (_customSecondaryHex == value) return;
            _customSecondaryHex = value ?? "";
            OnPropertyChanged();
            ClearAccentError();
        }
    }

    public string AccentError
    {
        get => _accentError;
        private set
        {
            if (_accentError == value) return;
            _accentError = value;
            OnPropertyChanged();
        }
    }

    private void ClearAccentError()
    {
        if (!string.IsNullOrEmpty(_accentError)) AccentError = "";
    }

    private StylePackOption CurrentPack()
        => StylePacks.FirstOrDefault(p => string.Equals(p.Id, _settings.Settings.StylePack, StringComparison.OrdinalIgnoreCase)) ?? StylePacks[0];

    private void SelectStylePack(string? packId)
    {
        if (string.IsNullOrWhiteSpace(packId)) return;
        var pack = StylePacks.FirstOrDefault(p => string.Equals(p.Id, packId, StringComparison.OrdinalIgnoreCase));
        if (pack == null) return;

        AccentError = "";
        _customAccentHex = pack.AccentHex;
        _customSecondaryHex = pack.SecondaryHex;
        OnPropertyChanged(nameof(CustomAccentHex));
        OnPropertyChanged(nameof(CustomSecondaryHex));
        _settings.Update(s =>
        {
            s.StylePack = pack.Id;
            s.UseCustomAccent = false;
            s.AccentHex = pack.AccentHex;
            s.AccentSecondaryHex = pack.SecondaryHex;
        });
    }

    private void PresetAccent(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        var normalized = NormalizeHex(hex);
        CustomAccentHex = normalized;
        var secondary = NormalizeHex(CustomSecondaryHex);
        if (!ColorUtils.IsValidHex(secondary)) secondary = CurrentPack().SecondaryHex;
        ApplyColors(normalized, secondary);
    }

    private void PresetSecondaryAccent(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        var normalized = NormalizeHex(hex);
        CustomSecondaryHex = normalized;
        var primary = NormalizeHex(CustomAccentHex);
        if (!ColorUtils.IsValidHex(primary)) primary = CurrentPack().AccentHex;
        ApplyColors(primary, normalized);
    }

    private void ApplyCustomAccent()
    {
        var primary = NormalizeHex(CustomAccentHex);
        var secondary = NormalizeHex(CustomSecondaryHex);
        if (!ColorUtils.IsValidHex(primary) || !ColorUtils.IsValidHex(secondary))
        {
            AccentError = "Enter 6-digit hex colors, like #3DAEE9 and #00FF99.";
            return;
        }
        ApplyColors(primary, secondary);
    }

    private void ApplyColors(string primary, string secondary)
    {
        AccentError = "";
        if (_customAccentHex != primary) CustomAccentHex = primary;
        if (_customSecondaryHex != secondary) CustomSecondaryHex = secondary;
        _settings.Update(s =>
        {
            s.UseCustomAccent = true;
            s.AccentHex = primary;
            s.AccentSecondaryHex = secondary;
        });
    }

    private void UseThemeAccent()
    {
        var pack = CurrentPack();
        AccentError = "";
        _customAccentHex = pack.AccentHex;
        _customSecondaryHex = pack.SecondaryHex;
        OnPropertyChanged(nameof(CustomAccentHex));
        OnPropertyChanged(nameof(CustomSecondaryHex));
        _settings.Update(s =>
        {
            s.UseCustomAccent = false;
            s.AccentHex = pack.AccentHex;
            s.AccentSecondaryHex = pack.SecondaryHex;
        });
    }

    private static string NormalizeHex(string? hex)
    {
        var text = (hex ?? "").Trim();
        if (text.Length == 0) return "";
        if (!text.StartsWith('#')) text = "#" + text;
        return text.ToUpperInvariant();
    }

    private IReadOnlyList<StylePackOption> BuildStylePacks()
    {
        var selected = _settings.Settings.StylePack;
        return new List<StylePackOption>
        {
            new("breeze", "Breeze Glass", "KDE · crisp ocean blue",
                "Crisp desktop blue over deep navy. Clean lines, fast focus, subtle frost.",
                "#0B1420", "#18232E", "#3DAEE9", "#27AE60",
                string.Equals(selected, "breeze", StringComparison.OrdinalIgnoreCase)),
            new("adwaita", "Adwaita Frost", "GNOME · calm system blue",
                "Quiet GNOME calm with soft frost, boxed groups and gentle contrast.",
                "#241F31", "#3D3846", "#3584E4", "#62A0EA",
                string.Equals(selected, "adwaita", StringComparison.OrdinalIgnoreCase)),
            new("hyprland", "Hyprland Aurora", "Compositor · neon cyan → green",
                "Rounded blur panes, 45° gradient edges, glow and album-lit aurora.",
                "#0F0C1A", "#292147", "#33CCFF", "#00FF99",
                string.Equals(selected, "hyprland", StringComparison.OrdinalIgnoreCase)),
            new("quartz", "Liquid Quartz", "Prism · clear floating glass",
                "Near-clear floating panes, concentric curves and prismatic rims.",
                "#0A0C10", "#252C35", "#8FD3FF", "#B7A6FF",
                string.Equals(selected, "quartz", StringComparison.OrdinalIgnoreCase)),
            new("retro", "Retro Terminal", "CRT · phosphor green",
                "Smoked CRT glass, scanlines, corner brackets and terminal type.",
                "#070B0A", "#162621", "#33FF9A", "#FFB000",
                string.Equals(selected, "retro", StringComparison.OrdinalIgnoreCase))
        };
    }

    private static IReadOnlyList<AccentPreset> BuildAccentPresets() => new List<AccentPreset>
    {
        new("#3DAEE9", "Breeze Blue"),
        new("#3584E4", "GNOME Blue"),
        new("#33CCFF", "Aurora Cyan"),
        new("#33FF9A", "Phosphor"),
        new("#8B5CF6", "Violet"),
        new("#F472B6", "Pink"),
        new("#FF7A45", "Coral"),
        new("#F59E0B", "Amber")
    };

    private static IReadOnlyList<AccentPreset> BuildSecondaryAccentPresets() => new List<AccentPreset>
    {
        new("#00FF99", "Aurora Green"),
        new("#27AE60", "Breeze Green"),
        new("#62A0EA", "Frost Blue"),
        new("#B7A6FF", "Quartz Violet"),
        new("#FFB000", "Amber"),
        new("#F472B6", "Pink"),
        new("#FF7A45", "Coral"),
        new("#33FF9A", "Phosphor")
    };

    private static IReadOnlyList<ChoiceOption> BuildChoices(string group, params (string Value, string Label)[] items)
        => items.Select(i => new ChoiceOption(group, i.Value, i.Label)).ToList();

    private void SelectChoice(ChoiceOption? option)
    {
        if (option == null) return;
        switch (option.Group)
        {
            case "density":
                _settings.Update(s => s.Density = option.Value);
                break;
            case "background":
                _settings.Update(s => s.BackgroundStyle = option.Value);
                break;
            case "sidebar":
                _settings.Update(s => s.SidebarMode = option.Value);
                break;
            case "player":
                _settings.Update(s => s.PlayerLayout = option.Value);
                break;
            case "font":
                _settings.Update(s => s.FontChoice = option.Value);
                break;
            case "wheel":
                _settings.Update(s => s.WheelStyle = option.Value);
                break;
            case "quality":
                if (int.TryParse(option.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kbps))
                {
                    kbps = kbps is 96 or 160 or 320 ? kbps : 160;
                    _settings.Update(s => s.AudioQualityKbps = kbps);
                }
                break;
        }
    }

    private static void SyncChoices(IReadOnlyList<ChoiceOption> options, string group, string current)
    {
        foreach (var option in options)
        {
            if (!string.Equals(option.Group, group, StringComparison.Ordinal)) continue;
            option.IsSelected = string.Equals(option.Value, current, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ------------------------------------------------------------------
    // Mix-and-match material sliders and switches
    // ------------------------------------------------------------------

    public double GlassOpacityPercent
    {
        get => Math.Round(_settings.Settings.GlassOpacity * 100);
        set
        {
            var v = Math.Clamp(Math.Round(value), 35, 92);
            if (Math.Abs(_settings.Settings.GlassOpacity * 100 - v) < 0.01) return;
            _settings.Update(s => s.GlassOpacity = v / 100.0);
        }
    }

    public string GlassOpacityText => $"{GlassOpacityPercent:0}%";

    public double GlassBlur
    {
        get => Math.Clamp(_settings.Settings.GlassBlur, 0, 48);
        set
        {
            var v = Math.Clamp((int)Math.Round(value), 0, 48);
            if (_settings.Settings.GlassBlur == v) return;
            _settings.Update(s => s.GlassBlur = v);
        }
    }

    public string GlassBlurText => $"{GlassBlur:0}";

    public double CornerScale
    {
        get => Math.Round(Math.Clamp(_settings.Settings.CornerScale, 0.5, 1.5), 2);
        set
        {
            var v = Math.Round(Math.Clamp(Math.Round(value / 0.05) * 0.05, 0.5, 1.5), 2);
            if (Math.Abs(_settings.Settings.CornerScale - v) < 0.001) return;
            _settings.Update(s => s.CornerScale = v);
        }
    }

    public string CornerScaleText => $"{CornerScale:0.00}×";

    public bool MatchAlbumColors
    {
        get => _settings.Settings.MatchAlbumColors;
        set { if (_settings.Settings.MatchAlbumColors != value) _settings.Update(s => s.MatchAlbumColors = value); }
    }

    public bool ShowGrain
    {
        get => _settings.Settings.ShowGrain;
        set { if (_settings.Settings.ShowGrain != value) _settings.Update(s => s.ShowGrain = value); }
    }

    public bool ShowEqualizer
    {
        get => _settings.Settings.ShowEqualizer;
        set { if (_settings.Settings.ShowEqualizer != value) _settings.Update(s => s.ShowEqualizer = value); }
    }

    public bool VinylSleeve
    {
        get => _settings.Settings.VinylSleeve;
        set { if (_settings.Settings.VinylSleeve != value) _settings.Update(s => s.VinylSleeve = value); }
    }

    public bool ReducedMotion
    {
        get => _settings.Settings.ReducedMotion;
        set { if (_settings.Settings.ReducedMotion != value) _settings.Update(s => s.ReducedMotion = value); }
    }

    public bool ReduceEffects
    {
        get => _settings.Settings.ReduceEffects;
        set { if (_settings.Settings.ReduceEffects != value) _settings.Update(s => s.ReduceEffects = value); }
    }

    // ------------------------------------------------------------------
    // Desktop widgets
    // ------------------------------------------------------------------

    public bool ShowControlWheel
    {
        get => _settings.Settings.ShowControlWheel;
        set { if (_settings.Settings.ShowControlWheel != value) _settings.Update(s => s.ShowControlWheel = value); }
    }

    public bool WheelHoverExpand
    {
        get => _settings.Settings.WheelHoverExpand;
        set { if (_settings.Settings.WheelHoverExpand != value) _settings.Update(s => s.WheelHoverExpand = value); }
    }

    public bool WheelLargeTargets
    {
        get => _settings.Settings.WheelLargeTargets;
        set { if (_settings.Settings.WheelLargeTargets != value) _settings.Update(s => s.WheelLargeTargets = value); }
    }

    public bool ShowMiniPill
    {
        get => _settings.Settings.ShowMiniPill;
        set { if (_settings.Settings.ShowMiniPill != value) _settings.Update(s => s.ShowMiniPill = value); }
    }

    public bool ShowCompactBar
    {
        get => _settings.Settings.ShowCompactBar;
        set { if (_settings.Settings.ShowCompactBar != value) _settings.Update(s => s.ShowCompactBar = value); }
    }

    public bool ShowAlbumCard
    {
        get => _settings.Settings.ShowAlbumCard;
        set { if (_settings.Settings.ShowAlbumCard != value) _settings.Update(s => s.ShowAlbumCard = value); }
    }

    public bool WidgetsLocked
    {
        get => _settings.Settings.WidgetsLocked;
        set { if (_settings.Settings.WidgetsLocked != value) _settings.Update(s => s.WidgetsLocked = value); }
    }

    public bool WidgetsTopmost
    {
        get => _settings.Settings.WidgetsTopmost;
        set { if (_settings.Settings.WidgetsTopmost != value) _settings.Update(s => s.WidgetsTopmost = value); }
    }

    public bool ShowWidgetProgress
    {
        get => _settings.Settings.ShowWidgetProgress;
        set { if (_settings.Settings.ShowWidgetProgress != value) _settings.Update(s => s.ShowWidgetProgress = value); }
    }

    // ------------------------------------------------------------------
    // Embedded playback engine
    // ------------------------------------------------------------------

    public bool AudioNormalization
    {
        get => _settings.Settings.AudioNormalization;
        set { if (_settings.Settings.AudioNormalization != value) _settings.Update(s => s.AudioNormalization = value); }
    }

    public bool KeepEngineRunning
    {
        get => _settings.Settings.KeepEngineRunning;
        set { if (_settings.Settings.KeepEngineRunning != value) _settings.Update(s => s.KeepEngineRunning = value); }
    }

    public string EngineDeviceName
    {
        get => _settings.Settings.EngineDeviceName;
        set
        {
            var v = (value ?? "").Trim();
            if (v.Length == 0 || v.Length > 32) return;
            if (string.Equals(_settings.Settings.EngineDeviceName, v, StringComparison.Ordinal)) return;
            _settings.Update(s => s.EngineDeviceName = v);
        }
    }

    // ------------------------------------------------------------------
    // Behaviour
    // ------------------------------------------------------------------

    public bool LaunchAtStartup
    {
        get => _settings.Settings.LaunchAtStartup;
        set { if (_settings.Settings.LaunchAtStartup != value) _settings.Update(s => s.LaunchAtStartup = value); }
    }

    public bool StartMinimized
    {
        get => _settings.Settings.StartMinimized;
        set { if (_settings.Settings.StartMinimized != value) _settings.Update(s => s.StartMinimized = value); }
    }

    public bool CloseToTray
    {
        get => _settings.Settings.CloseToTray;
        set { if (_settings.Settings.CloseToTray != value) _settings.Update(s => s.CloseToTray = value); }
    }

    public bool UseGlobalHotkeys
    {
        get => _settings.Settings.UseGlobalHotkeys;
        set { if (_settings.Settings.UseGlobalHotkeys != value) _settings.Update(s => s.UseGlobalHotkeys = value); }
    }

    // ------------------------------------------------------------------
    // About / diagnostics
    // ------------------------------------------------------------------

    public string MemoryUsageText
    {
        get => _memoryUsageText;
        private set => SetProperty(ref _memoryUsageText, value);
    }

    public void StartMemoryMonitor()
    {
        UpdateMemoryUsage();
        if (!_memoryTimer.IsEnabled) _memoryTimer.Start();
    }

    public void StopMemoryMonitor() => _memoryTimer.Stop();

    private void UpdateMemoryUsage()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var mb = process.WorkingSet64 / (1024.0 * 1024.0);
            MemoryUsageText = $"Goatify app: {mb:0} MB";
        }
        catch
        {
            MemoryUsageText = "";
        }
    }

    // ------------------------------------------------------------------
    // Synchronization from settings
    // ------------------------------------------------------------------

    private void UpdateDerivedFromSettings()
    {
        var s = _settings.Settings;

        _customAccentHex = ColorUtils.IsValidHex(s.AccentHex) ? NormalizeHex(s.AccentHex) : CurrentPack().AccentHex;
        _customSecondaryHex = ColorUtils.IsValidHex(s.AccentSecondaryHex) ? NormalizeHex(s.AccentSecondaryHex) : CurrentPack().SecondaryHex;
        OnPropertyChanged(nameof(CustomAccentHex));
        OnPropertyChanged(nameof(CustomSecondaryHex));

        foreach (var pack in StylePacks)
        {
            pack.IsSelected = string.Equals(pack.Id, s.StylePack, StringComparison.OrdinalIgnoreCase);
        }

        var activePrimary = s.UseCustomAccent && ColorUtils.IsValidHex(s.AccentHex) ? NormalizeHex(s.AccentHex) : "";
        var activeSecondary = s.UseCustomAccent && ColorUtils.IsValidHex(s.AccentSecondaryHex) ? NormalizeHex(s.AccentSecondaryHex) : "";
        foreach (var preset in AccentPresets)
            preset.IsSelected = activePrimary.Length > 0 && string.Equals(preset.Hex, activePrimary, StringComparison.OrdinalIgnoreCase);
        foreach (var preset in SecondaryAccentPresets)
            preset.IsSelected = activeSecondary.Length > 0 && string.Equals(preset.Hex, activeSecondary, StringComparison.OrdinalIgnoreCase);

        SyncChoices(DensityOptions, "density", s.Density);
        SyncChoices(BackgroundOptions, "background", s.BackgroundStyle);
        SyncChoices(SidebarOptions, "sidebar", s.SidebarMode);
        SyncChoices(PlayerLayoutOptions, "player", s.PlayerLayout);
        SyncChoices(FontOptions, "font", s.FontChoice);
        SyncChoices(WheelStyleOptions, "wheel", s.WheelStyle);
        SyncChoices(QualityOptions, "quality", s.AudioQualityKbps.ToString(CultureInfo.InvariantCulture));

        OnPropertyChanged(nameof(UseCustomAccent));
        OnPropertyChanged(nameof(SelectedPackName));
        OnPropertyChanged(nameof(AccentModeText));
        OnPropertyChanged(nameof(GlassOpacityText));
        OnPropertyChanged(nameof(GlassBlurText));
        OnPropertyChanged(nameof(CornerScaleText));
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            UpdateDerivedFromSettings();
            OnAllPropertiesChanged();
        });
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _memoryTimer.Stop();
        _settings.Changed -= OnSettingsChanged;
        _services.Auth.AuthStateChanged -= OnAuthStateChanged;
    }
}
