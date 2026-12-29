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
using Goatify.Services.Playback;
using Goatify.Services.Spotify;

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
    private readonly AppServices _services;
    private readonly SettingsService _settings;
    private readonly SemaphoreSlim _profileGate = new(1, 1);
    private readonly DispatcherTimer _memoryTimer;
    private readonly DispatcherTimer _sliderTimer;
    private Action<AppSettings>? _pendingSliderUpdate;
    private double? _pendingGlassOpacity;
    private double? _pendingGlassBlur;
    private double? _pendingCornerScale;
    private bool _sliderFlushInProgress;

    private bool _isPairing;
    private bool _isWaitingForBrowser;
    private string _spotifyClientId = "";
    private string _pairingCode = "";
    private string _pairingUrl = "https://spotify.com/pair";
    private string _customAccentHex = "";
    private string _customSecondaryHex = "";
    private string _accentError = "";
    private string _statusMessage = "";
    private bool _statusIsError;
    private readonly SoloistService _soloist;
    private string _soloistApiKey = "";
    private bool _soloistBusy;
    private string _soloistStatus = "";
    private string _soloistError = "";
    private bool _soloistChangeKey;
    private bool _isConnecting;
    private bool _isDisconnecting;
    private bool _isConnected;
    private UserProfile? _profile;
    private string _memoryUsageText = "";
    private bool _disposed;

    public SettingsViewModel(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _settings = services.Settings;
        _soloist = services.Soloist;

        _isConnected = services.IsDemoMode || services.Auth.IsFullyConnected;
        _spotifyClientId = (services.Settings.Settings.SpotifyClientId ?? "").Trim();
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
        ConnectLibraryCommand = new AsyncRelayCommand(ConnectLibraryAsync, () => CanConnectLibrary);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => CanDisconnect);
        SaveSoloistKeyCommand = new AsyncRelayCommand(SaveSoloistKeyAsync, () => CanSaveSoloist);
        CancelSoloistKeyChangeCommand = new RelayCommand(CancelSoloistKeyChange);
        ChangeSoloistKeyCommand = new RelayCommand(ChangeSoloistKey);
        TurnOffSoloistCommand = new AsyncRelayCommand(TurnOffSoloistAsync, () => CanTurnOffSoloist);
        OpenSoloistKeyPageCommand = new RelayCommand(OpenSoloistKeyPage);
        OpenPairingCommand = new RelayCommand(OpenPairing);
        OpenDeveloperDashboardCommand = new RelayCommand(OpenDeveloperDashboard);
        CopyRedirectUriCommand = new RelayCommand(CopyRedirectUri);
        CancelPairingCommand = new RelayCommand(CancelPairing);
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

        // Sliders fire many changes per second while dragging. Coalesce them into ~14 theme
        // updates per second so the live preview stays smooth instead of stuttering.
        _sliderTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
        _sliderTimer.Tick += (_, _) => FlushSliderUpdates();

        _settings.Changed += OnSettingsChanged;
        _services.Auth.AuthStateChanged += OnAuthStateChanged;
        _services.Auth.PairingStarted += OnPairingStarted;
        _services.Engine.StatusChanged += OnEngineStatusChanged;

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
    public AsyncRelayCommand ConnectLibraryCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public AsyncRelayCommand SaveSoloistKeyCommand { get; }
    public RelayCommand CancelSoloistKeyChangeCommand { get; }
    public RelayCommand ChangeSoloistKeyCommand { get; }
    public AsyncRelayCommand TurnOffSoloistCommand { get; }
    public RelayCommand OpenSoloistKeyPageCommand { get; }
    public RelayCommand OpenPairingCommand { get; }
    public RelayCommand OpenDeveloperDashboardCommand { get; }
    public RelayCommand CopyRedirectUriCommand { get; }
    public RelayCommand CancelPairingCommand { get; }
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
    public string AboutVersionText => "Goatify 2.1.0";

    // ------------------------------------------------------------------
    // Spotify account
    // ------------------------------------------------------------------

    /// <summary>True while a pairing code is active and Spotify waits for approval.</summary>
    public bool IsPairing
    {
        get => _isPairing;
        private set
        {
            if (SetProperty(ref _isPairing, value)) OnPropertyChanged(nameof(ShowConnectIntro));
        }
    }

    public bool ShowConnectIntro => !_isPairing;

    public string PairingCode
    {
        get => _pairingCode;
        private set
        {
            if (SetProperty(ref _pairingCode, value ?? "")) OnPropertyChanged(nameof(PairingCodeDisplay));
        }
    }

    /// <summary>The pairing code exactly as Spotify shows it, for example "T7TJ8F".</summary>
    public string PairingCodeDisplay => (_pairingCode ?? "").Trim();

    public string PairingUrl => _pairingUrl;

    /// <summary>True when the built-in player is linked to the Spotify account.</summary>
    public bool HasPlaybackLink => IsDemoMode || _services.Auth.IsAuthenticated;

    /// <summary>True when the library (Web API) login from the user's own Spotify app is stored.</summary>
    public bool HasLibraryAccess => IsDemoMode || _services.Auth.HasApiAccess;

    /// <summary>True when the library login is still missing.</summary>
    public bool NeedsLibraryLogin => !IsDemoMode && !_services.Auth.HasApiAccess;

    /// <summary>True when the player link is still missing.</summary>
    public bool NeedsPlaybackLink => !IsDemoMode && !_services.Auth.IsAuthenticated;

    // ------------------------------------------------------------------
    // Spotify Soloist (Spotify's official headless player)
    // ------------------------------------------------------------------

    /// <summary>The Soloist API key typed by the user. It is never written to settings.json.</summary>
    public string SoloistApiKey
    {
        get => _soloistApiKey;
        set
        {
            var next = (value ?? "").Trim();
            if (_soloistApiKey == next) return;
            _soloistApiKey = next;
            OnPropertyChanged();
            if (_soloistError.Length > 0)
            {
                _soloistError = "";
                OnPropertyChanged(nameof(SoloistErrorText));
                OnPropertyChanged(nameof(HasSoloistError));
            }
            OnPropertyChanged(nameof(CanSaveSoloist));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>True when Spotify Soloist is installed with a saved API key and is the player Goatify uses.</summary>
    public bool HasSoloistReady => !IsDemoMode && _soloist.IsReady;

    /// <summary>True while Spotify Soloist still needs to be set up.</summary>
    public bool NeedsSoloistSetup => !IsDemoMode && !_soloist.IsReady;

    /// <summary>True when either player option is ready (Soloist or the pairing-code engine).</summary>
    public bool PlayerReady => HasSoloistReady || HasPlaybackLink;

    public bool SoloistBusy => _soloistBusy;
    public bool CanSaveSoloist => !IsBusy && !_soloistBusy && !IsDemoMode && SoloistService.LooksLikeApiKey(_soloistApiKey) && (!HasSoloistReady || _soloistChangeKey);
    public string SoloistSaveButtonText => _soloistBusy ? "Setting up…" : (HasSoloistReady && _soloistChangeKey) ? "Save new key" : "Save key and use Spotify Soloist";
    public string SoloistStatusText => _soloistStatus;
    public bool HasSoloistStatus => !string.IsNullOrWhiteSpace(_soloistStatus);
    public string SoloistErrorText => _soloistError;
    public bool HasSoloistError => !string.IsNullOrWhiteSpace(_soloistError);

    /// <summary>True while the key input is shown (no key yet, or the user chose Change key).</summary>
    public bool SoloistSetupVisible => !IsDemoMode && (!_soloist.IsReady || _soloistChangeKey);

    /// <summary>True while the green "Soloist is ready" block is shown.</summary>
    public bool ShowSoloistReady => !IsDemoMode && _soloist.IsReady && !_soloistChangeKey;

    /// <summary>Demo mode plays sample music, so the real player card is hidden there.</summary>
    public bool ShowPlayerCard => !IsDemoMode;

    public bool CanChangeSoloist => HasSoloistReady && !IsBusy && !_soloistBusy && !IsDemoMode;
    public bool CanTurnOffSoloist => CanChangeSoloist;

    /// <summary>The engine's Soloist error (rejected key, stopped process, pairing hint), shown under the ready block.</summary>
    public string SoloistEngineErrorText => HasSoloistReady ? _services.Engine.LastError ?? "" : "";
    public bool HasSoloistEngineError => SoloistEngineErrorText.Length > 0;

    /// <summary>Spotify app Client ID typed by the user. Saved to settings.json (not a secret).</summary>
    public string SpotifyClientId
    {
        get => _spotifyClientId;
        set
        {
            var next = (value ?? "").Trim();
            if (_spotifyClientId == next) return;
            _spotifyClientId = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowClientIdHint));
            _settings.Update(s => s.SpotifyClientId = next);
            RaiseBusyProperties();
        }
    }

    /// <summary>Redirect URI that the user's Spotify app must list.</summary>
    public string RedirectUriText => SpotifyAuthService.WebRedirectUri;

    public bool IsWaitingForBrowser
    {
        get => _isWaitingForBrowser;
        private set
        {
            if (SetProperty(ref _isWaitingForBrowser, value)) RaiseBusyProperties();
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
    public string AccountSourceText => IsDemoMode ? "Demo preview account" : "Connected · library and player ready";
    public bool HasCountry => !string.IsNullOrWhiteSpace(Profile?.Country);
    public string CountryText => HasCountry ? $"Account region · {Profile!.Country}" : "";
    public bool ShowFreeTierNote => IsConnected && !IsPremium && !IsDemoMode && Profile?.Product is { Length: > 0 };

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
    public string ConnectButtonText => _isConnecting && !_isWaitingForBrowser ? "Waiting for you…" : "Link player";
    public string LibraryButtonText => _isWaitingForBrowser ? "Waiting in your browser…" : "Log in with browser";
    public bool CanConnect => !IsBusy && !IsDemoMode && !HasPlaybackLink;
    public bool CanConnectLibrary => !IsBusy && !IsDemoMode && !HasLibraryAccess;

    /// <summary>Shows a short hint when the typed Client ID cannot be right (too long or not hexadecimal).</summary>
    public bool ShowClientIdHint => NeedsLibraryLogin && _spotifyClientId.Length >= 20 && !SpotifyAuthService.LooksLikeClientId(_spotifyClientId);
    public bool CanDisconnect => IsConnected && !IsBusy && !IsDemoMode;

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
        if (_disposed) return;
        StartMemoryMonitor();
    }

    public void OnViewUnloaded()
    {
        FlushSliderUpdates();
        StopMemoryMonitor();
    }

    private void QueueSliderUpdate(Action<AppSettings> mutate)
    {
        _pendingSliderUpdate = mutate;
        if (!_sliderTimer.IsEnabled) _sliderTimer.Start();
    }

    private void FlushSliderUpdates()
    {
        _sliderTimer.Stop();
        var pending = _pendingSliderUpdate;
        _pendingSliderUpdate = null;
        if (pending == null || _disposed) return;
        // Settings.Update raises Changed synchronously on this thread. Skip the full-view binding
        // refresh for slider ticks; the theme listener still repaints and only the slider readouts
        // are raised below.
        _sliderFlushInProgress = true;
        try
        {
            _settings.Update(pending);
        }
        finally
        {
            _sliderFlushInProgress = false;
        }
        _pendingGlassOpacity = null;
        _pendingGlassBlur = null;
        _pendingCornerScale = null;
        OnPropertyChanged(nameof(GlassOpacityPercent));
        OnPropertyChanged(nameof(GlassOpacityText));
        OnPropertyChanged(nameof(GlassBlur));
        OnPropertyChanged(nameof(GlassBlurText));
        OnPropertyChanged(nameof(CornerScale));
        OnPropertyChanged(nameof(CornerScaleText));
    }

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
        if (_disposed) return;

        // Returning to Settings while a code is still waiting shows it again.
        var pairing = _services.Auth.Pairing;
        if (pairing != null && !IsConnected)
        {
            ApplyPairing(pairing);
        }
    }

    private void ApplyPairing(SpotifyPairingInfo info)
    {
        _pairingUrl = string.IsNullOrWhiteSpace(info.VerificationUrl) ? "https://spotify.com/pair" : info.VerificationUrl;
        PairingCode = info.Code;
        IsPairing = true;
        OnPropertyChanged(nameof(PairingUrl));
    }

    private void OnPairingStarted(object? sender, SpotifyPairingInfo info)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            ApplyPairing(info);
            SetStatus("Enter the code on spotify.com/pair to finish. This page updates on its own.", false);
        });
    }

    private async Task ConnectAsync()
    {
        if (IsBusy || IsDemoMode) return;
        IsConnecting = true;
        IsWaitingForBrowser = false;
        try
        {
            await RunPairingAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify player link failed in Settings", ex);
            SetStatus("Spotify player link failed. Please try again.", true);
        }
        finally
        {
            IsConnecting = false;
            IsPairing = false;
            PairingCode = "";
        }
    }

    private async Task ConnectLibraryAsync()
    {
        if (IsBusy || IsDemoMode) return;
        var clientId = (SpotifyClientId ?? "").Trim();
        if (!SpotifyAuthService.LooksLikeClientId(clientId))
        {
            SetStatus("Paste the 32-character Client ID from your Spotify app first.", true);
            return;
        }

        IsConnecting = true;
        IsWaitingForBrowser = true;
        IsPairing = false;
        PairingCode = "";
        SetStatus("Finish the login in your browser. This page updates on its own.", false);
        try
        {
            var ok = await _services.Auth.ConnectLibraryAsync(clientId);
            if (!ok)
            {
                SetStatus(_services.Auth.LastError ?? "Library login did not complete. Try again.", true);
                return;
            }

            await RefreshConnectionStateAsync();
            if (NeedsPlaybackLink)
            {
                // One setup run: continue with the player link so the user only approves twice in a row.
                IsWaitingForBrowser = false;
                SetStatus("Library connected. Now link the in-app player.", false);
                await RunPairingAsync();
            }
            else
            {
                SetStatus("Library connected. Goatify now shows all your playlists and liked songs.", false);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify library login failed in Settings", ex);
            SetStatus("Spotify sign-in failed. Please try again.", true);
        }
        finally
        {
            IsWaitingForBrowser = false;
            IsConnecting = false;
            IsPairing = false;
            PairingCode = "";
        }
    }

    private async Task RunPairingAsync()
    {
        PairingCode = "";
        IsPairing = false;
        SetStatus("Starting the player link…", false);
        var ok = await _services.Auth.ConnectAsync();
        if (!ok)
        {
            SetStatus(_services.Auth.LastError ?? "Spotify sign-in did not complete. Try again.", true);
            return;
        }

        await RefreshConnectionStateAsync();
        if (IsConnected)
        {
            SetStatus("Spotify is connected. Goatify can now play your music with its built-in engine.", false);
        }
        else if (NeedsLibraryLogin)
        {
            SetStatus("Player linked. Now finish the library login above.", false);
        }
        else
        {
            SetStatus("Player link finished, but the account is not ready. Try again.", true);
        }
    }

    private void OpenDeveloperDashboard()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://developer.spotify.com/dashboard") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Could not open the Spotify developer dashboard", ex);
            SetStatus("Could not open your browser. Visit developer.spotify.com/dashboard.", true);
        }
    }

    private void OpenSoloistKeyPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(SoloistService.ApiKeyPageUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Could not open the Spotify Soloist API key page", ex);
            SetStatus("Could not open your browser. Visit developer.spotify.com/dashboard/soloist.", true);
        }
    }

    private async Task SaveSoloistKeyAsync()
    {
        if (IsBusy || _soloistBusy || IsDemoMode) return;
        var key = (_soloistApiKey ?? "").Trim();
        if (!SoloistService.LooksLikeApiKey(key))
        {
            _soloistError = "Paste the API key from developer.spotify.com/dashboard/soloist.";
            OnPropertyChanged(nameof(SoloistErrorText));
            OnPropertyChanged(nameof(HasSoloistError));
            return;
        }

        _soloistError = "";
        _soloistBusy = true;
        _soloistStatus = "Preparing Spotify Soloist…";
        RaiseSoloistProperties();
        try
        {
            var progress = new Progress<string>(text => RunOnUi(() =>
            {
                _soloistStatus = text;
                OnPropertyChanged(nameof(SoloistStatusText));
                OnPropertyChanged(nameof(HasSoloistStatus));
            }));
            await _soloist.SaveApiKeyAsync(key, progress);
            _soloistApiKey = "";
            OnPropertyChanged(nameof(SoloistApiKey));
            _soloistBusy = false;
            _soloistStatus = "";
            _soloistChangeKey = false;
            RaiseSoloistProperties();
            SetStatus("Spotify Soloist is ready. Goatify now plays through Spotify's own player.", false);
            await _services.Playback.RestartEngineAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify Soloist setup failed", ex);
            _soloistBusy = false;
            _soloistStatus = "";
            _soloistError = string.IsNullOrWhiteSpace(ex.Message) ? "Spotify Soloist setup failed. Try again." : ex.Message;
            RaiseSoloistProperties();
        }
    }

    private void ChangeSoloistKey()
    {
        if (!CanChangeSoloist) return;
        _soloistChangeKey = true;
        _soloistError = "";
        _soloistStatus = "";
        RaiseSoloistProperties();
    }

    private void CancelSoloistKeyChange()
    {
        if (!_soloistChangeKey) return;
        _soloistChangeKey = false;
        _soloistApiKey = "";
        _soloistError = "";
        OnPropertyChanged(nameof(SoloistApiKey));
        RaiseSoloistProperties();
    }

    /// <summary>Removes the Soloist key and session so Goatify falls back to the bundled player. Account logins stay.</summary>
    private async Task TurnOffSoloistAsync()
    {
        if (!CanTurnOffSoloist) return;
        _soloistBusy = true;
        _soloistError = "";
        _soloistStatus = "Turning off Spotify Soloist…";
        RaiseSoloistProperties();
        try
        {
            await _services.Engine.StopAsync();
            _services.Engine.ForgetSoloistLogin();
            _soloistChangeKey = false;
            _soloistApiKey = "";
            _soloistStatus = "";
            _soloistBusy = false;
            OnPropertyChanged(nameof(SoloistApiKey));
            RaiseSoloistProperties();
            SetStatus("Spotify Soloist is turned off. Goatify uses the built-in player again.", false);
            await _services.Playback.RestartEngineAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Turning off Spotify Soloist failed", ex);
            _soloistBusy = false;
            _soloistStatus = "";
            _soloistError = "Spotify Soloist could not be turned off. Try again.";
            RaiseSoloistProperties();
        }
    }

    private void OnEngineStatusChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(SoloistEngineErrorText));
            OnPropertyChanged(nameof(HasSoloistEngineError));
        });
    }

    private void RaiseSoloistProperties()
    {
        OnPropertyChanged(nameof(HasSoloistReady));
        OnPropertyChanged(nameof(NeedsSoloistSetup));
        OnPropertyChanged(nameof(PlayerReady));
        OnPropertyChanged(nameof(SoloistBusy));
        OnPropertyChanged(nameof(CanSaveSoloist));
        OnPropertyChanged(nameof(SoloistSaveButtonText));
        OnPropertyChanged(nameof(SoloistStatusText));
        OnPropertyChanged(nameof(HasSoloistStatus));
        OnPropertyChanged(nameof(SoloistErrorText));
        OnPropertyChanged(nameof(HasSoloistError));
        OnPropertyChanged(nameof(SoloistSetupVisible));
        OnPropertyChanged(nameof(ShowSoloistReady));
        OnPropertyChanged(nameof(CanChangeSoloist));
        OnPropertyChanged(nameof(CanTurnOffSoloist));
        OnPropertyChanged(nameof(SoloistEngineErrorText));
        OnPropertyChanged(nameof(HasSoloistEngineError));
        CommandManager.InvalidateRequerySuggested();
    }

    private void CopyRedirectUri()
    {
        try
        {
            Clipboard.SetText(SpotifyAuthService.WebRedirectUri);
            SetStatus($"Redirect URI copied: {SpotifyAuthService.WebRedirectUri}", false);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not copy the redirect URI", ex);
            SetStatus($"Copy this Redirect URI into your Spotify app: {SpotifyAuthService.WebRedirectUri}", true);
        }
    }

    private void OpenPairing()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_pairingUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Could not open the Spotify pairing page", ex);
            SetStatus("Could not open your browser. Visit spotify.com/pair and enter the code shown above.", true);
        }
    }

    private void CancelPairing()
    {
        _services.Auth.CancelConnect();
        SetStatus("Spotify sign-in was canceled.", false);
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
            var connected = demo || _services.Auth.IsFullyConnected;
            IsConnected = connected;
            RaiseConnectionProperties();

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
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(HasPlaybackLink));
        OnPropertyChanged(nameof(HasLibraryAccess));
        OnPropertyChanged(nameof(NeedsLibraryLogin));
        OnPropertyChanged(nameof(NeedsPlaybackLink));
        OnPropertyChanged(nameof(ShowClientIdHint));
        RaiseSoloistProperties();
        RaiseBusyProperties();
    }

    private void RaiseBusyProperties()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsDisconnecting));
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(LibraryButtonText));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanConnectLibrary));
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(CanSaveSoloist));
        CommandManager.InvalidateRequerySuggested();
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
        get => _pendingGlassOpacity ?? Math.Round(_settings.Settings.GlassOpacity * 100);
        set
        {
            var v = Math.Clamp(Math.Round(value), 35, 92);
            // Compare against the queued target, not the persisted value: dragging 50 → 54 → 50
            // inside one timer tick must end at 50.
            if (Math.Abs((_pendingGlassOpacity ?? Math.Round(_settings.Settings.GlassOpacity * 100)) - v) < 0.01) return;
            _pendingGlassOpacity = v;
            QueueSliderUpdate(s => s.GlassOpacity = v / 100.0);
        }
    }

    public string GlassOpacityText => $"{GlassOpacityPercent:0}%";

    public double GlassBlur
    {
        get => _pendingGlassBlur ?? Math.Clamp(_settings.Settings.GlassBlur, 0, 48);
        set
        {
            var v = Math.Clamp((int)Math.Round(value), 0, 48);
            if (Math.Abs((_pendingGlassBlur ?? _settings.Settings.GlassBlur) - v) < 0.01) return;
            _pendingGlassBlur = v;
            QueueSliderUpdate(s => s.GlassBlur = v);
        }
    }

    public string GlassBlurText => $"{GlassBlur:0}";

    public double CornerScale
    {
        get => _pendingCornerScale ?? Math.Round(Math.Clamp(_settings.Settings.CornerScale, 0.5, 1.5), 2);
        set
        {
            var v = Math.Round(Math.Clamp(Math.Round(value / 0.05) * 0.05, 0.5, 1.5), 2);
            if (Math.Abs((_pendingCornerScale ?? _settings.Settings.CornerScale) - v) < 0.001) return;
            _pendingCornerScale = v;
            QueueSliderUpdate(s => s.CornerScale = v);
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

    public string EngineDeviceName
    {
        get => _settings.Settings.EngineDeviceName;
        set
        {
            var v = (value ?? "").Trim();
            if (v.Length == 0) return;
            if (v.Length > 40) v = v[..40];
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
        if (_disposed) return;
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

        var storedClientId = (s.SpotifyClientId ?? "").Trim();
        if (_spotifyClientId != storedClientId)
        {
            _spotifyClientId = storedClientId;
            OnPropertyChanged(nameof(SpotifyClientId));
        }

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
        // Slider flushes raise their own properties in FlushSliderUpdates; a full-view refresh
        // (PropertyChanged for every binding) would make the drag stutter.
        if (_sliderFlushInProgress) return;
        RunOnUi(() =>
        {
            if (_disposed || _sliderFlushInProgress) return;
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
        FlushSliderUpdates();
        _disposed = true;
        _sliderTimer.Stop();
        _memoryTimer.Stop();
        _settings.Changed -= OnSettingsChanged;
        _services.Auth.AuthStateChanged -= OnAuthStateChanged;
        _services.Auth.PairingStarted -= OnPairingStarted;
        _services.Engine.StatusChanged -= OnEngineStatusChanged;
    }
}
