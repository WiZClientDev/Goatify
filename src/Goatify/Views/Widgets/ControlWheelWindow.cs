using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services;
using Goatify.Services.Platform;

namespace Goatify.Views.Widgets;

/// <summary>
/// A never-activating desktop "settings wheel" for Goatify. It sits as a small glass knob
/// (or mini deck) and expands into a radial control surface with transport, volume,
/// seek, like, shuffle, repeat and app actions. No Spotify desktop app is involved.
/// </summary>
public sealed class ControlWheelWindow : Window
{
    // Collapsed knob host geometry (104 x 104 includes transparent shadow margin).
    public const double KnobWidth = 104;
    public const double KnobHeight = 104;
    private const double KnobCx = 52;
    private const double KnobCy = 52;
    private const double KnobRingR = 37;

    // Collapsed / expanded deck geometry.
    public const double DeckCollapsedWidth = 336;
    public const double DeckCollapsedHeight = 96;
    private const double DeckExpandedWidth = 368;
    private const double DeckExpandedHeight = 156;

    // Expanded radial wheel geometry.
    private const double WheelWidth = 340;
    private const double WheelHeight = 400;
    private const double WheelCx = 170;
    private const double WheelCy = 170;
    private const double DiscR = 150;
    private const double SeekR = 127;
    private const double VolumeR = 145;
    private const double TransportR = 78;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily DisplayFont = new("Segoe UI Variable Display, Segoe UI Semibold, Segoe UI");
    private static readonly FontFamily IconFont = ResolveFont("IconFont", "Segoe MDL2 Assets");
    private static readonly FontFamily MonoFont = new("Bahnschrift, Segoe UI");

    private static readonly Brush HoverOverlay = Freeze(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PressOverlay = Freeze(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private static readonly Brush FaintWhite = Freeze(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private static readonly Brush VeryFaintWhite = Freeze(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TextWhite = Freeze(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TextSoft = Freeze(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TransparentBrush = Brushes.Transparent;

    private readonly PlayerState _player;
    private readonly PlaybackService _playback;
    private readonly SettingsService _settings;

    private readonly Grid _root = new() { Background = Brushes.Transparent, ClipToBounds = false };
    private readonly Canvas _knobLayer = new() { Width = KnobWidth, Height = KnobHeight, Visibility = Visibility.Collapsed };
    private readonly Canvas _deckCollapsedLayer = new() { Width = DeckCollapsedWidth, Height = DeckCollapsedHeight, Visibility = Visibility.Collapsed };
    private readonly Canvas _wheelLayer = new() { Width = WheelWidth, Height = WheelHeight, Visibility = Visibility.Collapsed };
    private readonly Canvas _deckExpandedLayer = new() { Width = DeckExpandedWidth, Height = DeckExpandedHeight, Visibility = Visibility.Collapsed };
    private readonly Canvas _quickLayer = new() { Width = WheelWidth, Height = WheelHeight, IsHitTestVisible = true };

    // Expanded wheel elements.
    private Ellipse? _disc;
    private Path? _seekPath;
    private Path? _seekGlow;
    private Ellipse? _seekThumb;
    private Ellipse? _seekThumbHalo;
    private Path? _volumePath;
    private Path? _volumeGlow;
    private Ellipse? _volumeThumb;
    private Ellipse? _volumeThumbHalo;
    private Ellipse? _centerRing;
    private Ellipse? _quickGuideRing;
    private Button? _centerButton;
    private TextBlock? _centerGlyph;
    private Button? _prevButton;
    private Button? _nextButton;
    private Button? _volumeCenterButton;
    private TextBlock? _volumeCenterGlyph;
    private TextBlock? _volumeReadoutText;
    private Border? _captionFrame;
    private Border? _captionArt;
    private TextBlock? _captionArtFallback;
    private TextBlock? _captionTitle;
    private TextBlock? _captionArtist;
    private TextBlock? _captionTime;
    private readonly List<QuickButton> _quickButtons = [];

    // Collapsed knob elements.
    private Ellipse? _knobDisc;
    private Ellipse? _knobRim;
    private Border? _knobArtBorder;
    private TextBlock? _knobArtFallback;
    private Path? _knobProgressPath;
    private Ellipse? _knobProgressTrack;
    private TextBlock? _knobHoverGlyph;
    private Border? _knobHoverScrim;
    private Ellipse? _knobGlow;
    private Ellipse? _knobTrackBack;
    private bool? _knobHoverTarget;
    private readonly List<FrameworkElement> _knobElements = [];

    // Collapsed deck elements.
    private Border? _deckFrame;
    private Border? _deckArtBorder;
    private TextBlock? _deckArtFallback;
    private TextBlock? _deckTitle;
    private TextBlock? _deckArtist;
    private TextBlock? _deckPlayGlyph;
    private TextBlock? _deckVolumeGlyph;
    private Border? _deckProgressFill;

    // Expanded deck elements.
    private Border? _deckExpandedFrame;
    private Border? _deckExpandedArt;
    private TextBlock? _deckExpandedArtFallback;
    private TextBlock? _deckExpandedTitle;
    private TextBlock? _deckExpandedArtist;
    private TextBlock? _deckExpandedTime;
    private TextBlock? _deckExpandedPosition;
    private Slider? _deckSeekSlider;
    private TextBlock? _deckExpandedPlayGlyph;
    private readonly List<Button> _deckQuickButtons = [];
    private readonly List<TextBlock> _deckQuickGlyphs = [];

    private readonly DispatcherTimer _expandTimer;
    private readonly DispatcherTimer _collapseTimer;

    private string _style = "wheel";
    private bool _expanded;
    private bool _pinned;
    private bool _locked;
    private bool _showProgress = true;
    private bool _reduceEffects;
    private bool _hoverExpand;
    private bool _largeTargets;
    private double _anchorLeft;
    private double _anchorTop;
    private bool _pointerInside;
    private bool _menuOpen;
    private bool _closed;

    // Mouse/click/drag state.
    private bool _pressActive;
    private bool _isDragging;
    private double _dragStartLeft;
    private double _dragStartTop;
    private Point _dragStartCursorPx;
    private DateTime _expandedAtUtc = DateTime.MinValue;
    private bool _suppressSlider;
    private bool _deckSeeking;
    private bool _deckPointerSeeking;
    private ArcDragMode _arcDrag = ArcDragMode.None;
    private int _previewSeekMs;
    private int _previewVolume = 70;
    private double _volumeDragPercent = 70;
    private DateTime _lastVolumeDispatchUtc = DateTime.MinValue;
    private DateTime _lastSeekDispatchUtc = DateTime.MinValue;
    private int _muteRestoreVolume = 60;

    private ImageSource? _lastArt;
    private bool _artApplied;
    private int _refreshQueued;
    private bool _knobBuilt;
    private bool _wheelBuilt;
    private bool _deckCollapsedBuilt;
    private bool _deckExpandedBuilt;
    private double _lastKnobSweep = -1;
    private double _lastSeekSweep = -1;
    private double _lastVolumeSweep = -1;
    private readonly Dictionary<Button, bool> _toggleStates = new();

    public ControlWheelWindow(PlayerState player, PlaybackService playback, SettingsService settings, double initialLeft, double initialTop)
    {
        _player = player;
        _playback = playback;
        _settings = settings;
        _style = NormalizeStyle(settings.Settings.WheelStyle);
        _hoverExpand = settings.Settings.WheelHoverExpand;
        _largeTargets = settings.Settings.WheelLargeTargets;
        _anchorLeft = initialLeft;
        _anchorTop = initialTop;

        try
        {
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Goatify;component/Views/Widgets/WidgetStyles.xaml", UriKind.Absolute)
            });
        }
        catch
        {
            // The wheel is self-contained; the shared dictionary only provides the slider/menu styles.
        }

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Topmost = settings.Settings.WidgetsTopmost;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        ToolTipService.SetInitialShowDelay(this, 650);
        ToolTipService.SetShowDuration(this, 12000);

        _expandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(230) };
        _expandTimer.Tick += (_, _) =>
        {
            _expandTimer.Stop();
            if (!_expanded && !_closed && _pointerInside) Expand();
        };
        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(680) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (_expanded && !_closed && !_pinned && !_menuOpen && !_pointerInside && _arcDrag == ArcDragMode.None && !_isDragging)
            {
                Collapse();
            }
        };

        // Build only the layers the active style shows. Other layers are built when the style changes.
        EnsureStyleLayers();

        _root.Children.Add(_knobLayer);
        _root.Children.Add(_deckCollapsedLayer);
        _root.Children.Add(_wheelLayer);
        _root.Children.Add(_deckExpandedLayer);
        Content = _root;

        SourceInitialized += (_, _) =>
        {
            WindowEffects.MakeWidgetWindow(this);
            WidgetNative.MakeNonActivating(this);
            WidgetNative.SetTopmostNoActivate(this, Topmost);
            PositionCollapsed();
        };
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        LostMouseCapture += OnLostMouseCapture;
        MouseRightButtonUp += OnMouseRightButtonUp;
        PreviewMouseWheel += OnPreviewMouseWheel;
        MouseEnter += OnMouseEnterWindow;
        MouseLeave += OnMouseLeaveWindow;
        IsVisibleChanged += (_, _) => { if (IsVisible && !_closed) RefreshVisuals(); };
        Closed += OnClosed;

        _player.PropertyChanged += OnPlayerPropertyChanged;
        _settings.Changed += OnSettingsChanged;

        ApplyStyleVisuals();
        ApplyCollapsedLayout();
        ApplyEffects();
        RefreshVisuals(forceArt: true);
    }

    public event EventHandler? OpenMainRequested;

    public string CurrentStyle => _style;
    public bool IsExpanded => _expanded;

    private enum ArcDragMode
    {
        None,
        Volume,
        Seek
    }

    private sealed record QuickButton(string Id, Button Button, Border? LabelChip, double Angle);

    // -----------------------------------------------------------------
    // Public options
    // -----------------------------------------------------------------

    public void ApplyOptions(bool locked, bool showProgress, bool reduceEffects, bool topmost,
        string? wheelStyle = null, bool? hoverExpand = null, bool? largeTargets = null)
    {
        _locked = locked;
        _showProgress = showProgress;
        _reduceEffects = reduceEffects;
        _hoverExpand = hoverExpand ?? _hoverExpand;
        _largeTargets = largeTargets ?? _largeTargets;

        var style = NormalizeStyle(wheelStyle ?? _settings.Settings.WheelStyle);
        if (!string.Equals(style, _style, StringComparison.Ordinal))
        {
            var wasExpanded = _expanded;
            if (wasExpanded) Collapse(skipAnimation: true);
            _style = style;
            EnsureStyleLayers();
            _lastKnobSweep = -1;
            _lastSeekSweep = -1;
            _lastVolumeSweep = -1;
            ApplyStyleVisuals();
            if (wasExpanded) Expand();
            else ApplyCollapsedLayout();
        }
        else
        {
            ApplyStyleVisuals();
            if (!_expanded) PositionCollapsed();
        }

        if (_locked && (_isDragging || _pressActive)) EndDrag(save: false);
        ApplyEffects();

        if (Topmost != topmost) Topmost = topmost;
        if (new WindowInteropHelper(this).Handle != IntPtr.Zero)
        {
            try { WindowEffects.SetTopmost(this, topmost); } catch { }
            WidgetNative.SetTopmostNoActivate(this, topmost);
        }

        RefreshVisuals(forceArt: true);
    }

    public void CollapseFromOutside()
    {
        if (_expanded) Collapse();
    }

    private static string NormalizeStyle(string? style)
    {
        return style?.Trim().ToLowerInvariant() switch
        {
            "orb" => "orb",
            "ring" => "ring",
            "deck" => "deck",
            _ => "wheel"
        };
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        var s = _settings.Settings;
        if (!string.Equals(s.WheelStyle, _style, StringComparison.OrdinalIgnoreCase))
        {
            ApplyOptions(s.WidgetsLocked, s.ShowWidgetProgress, s.ReduceEffects, s.WidgetsTopmost,
                s.WheelStyle, s.WheelHoverExpand, s.WheelLargeTargets);
        }
    }

    // -----------------------------------------------------------------
    // Visual tree builders
    // -----------------------------------------------------------------

    /// <summary>Builds the visual layers for the active style only, saving memory and startup time.</summary>
    private void EnsureStyleLayers()
    {
        if (_style == "deck")
        {
            if (!_deckCollapsedBuilt)
            {
                _deckCollapsedBuilt = true;
                BuildDeckCollapsedLayer();
            }
            if (!_deckExpandedBuilt)
            {
                _deckExpandedBuilt = true;
                BuildDeckExpandedLayer();
            }
            return;
        }

        if (!_knobBuilt)
        {
            _knobBuilt = true;
            BuildKnobLayer();
            foreach (var element in _knobElements) _knobLayer.Children.Add(element);
        }
        if (!_wheelBuilt)
        {
            _wheelBuilt = true;
            BuildWheelLayer();
        }
    }

    private void BuildKnobLayer()
    {
        // Soft accent glow so the knob lifts off any wallpaper.
        _knobGlow = new Ellipse
        {
            Width = 98,
            Height = 98,
            Opacity = 0.5,
            IsHitTestVisible = false
        };
        _knobGlow.SetResourceReference(Shape.FillProperty, "AccentGlowBrush");
        Canvas.SetLeft(_knobGlow, KnobCx - 49);
        Canvas.SetTop(_knobGlow, KnobCy - 49);

        _knobDisc = new Ellipse
        {
            Width = 82,
            Height = 82,
            IsHitTestVisible = false
        };
        _knobDisc.SetResourceReference(Shape.FillProperty, "GlassStrongBrush");
        Canvas.SetLeft(_knobDisc, KnobCx - 41);
        Canvas.SetTop(_knobDisc, KnobCy - 41);

        // Dark backing ring keeps the progress track readable on bright wallpapers.
        _knobTrackBack = new Ellipse
        {
            Width = (KnobRingR + 3) * 2,
            Height = (KnobRingR + 3) * 2,
            Stroke = Freeze(Color.FromArgb(0x66, 0x00, 0x00, 0x00)),
            StrokeThickness = 5.5,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_knobTrackBack, KnobCx - KnobRingR - 3);
        Canvas.SetTop(_knobTrackBack, KnobCy - KnobRingR - 3);

        _knobProgressTrack = new Ellipse
        {
            Width = KnobRingR * 2,
            Height = KnobRingR * 2,
            Stroke = FaintWhite,
            StrokeThickness = 3,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_knobProgressTrack, KnobCx - KnobRingR);
        Canvas.SetTop(_knobProgressTrack, KnobCy - KnobRingR);

        _knobRim = new Ellipse
        {
            Width = 81,
            Height = 81,
            StrokeThickness = 1.2,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
        _knobRim.SetResourceReference(Shape.StrokeProperty, "GlassBorderBrush");
        Canvas.SetLeft(_knobRim, KnobCx - 40.5);
        Canvas.SetTop(_knobRim, KnobCy - 40.5);

        _knobArtFallback = new TextBlock
        {
            Text = "G",
            FontFamily = DisplayFont,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        _knobArtBorder = new Border
        {
            Width = 62,
            Height = 62,
            CornerRadius = new CornerRadius(31),
            Background = new LinearGradientBrush(Color.FromRgb(0x3D, 0xAE, 0xE9), Color.FromRgb(0x2D, 0x6F, 0xB8), 35),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_knobArtBorder, KnobCx - 31);
        Canvas.SetTop(_knobArtBorder, KnobCy - 31);

        var artHost = new Grid { Width = 62, Height = 62, IsHitTestVisible = false };
        artHost.Children.Add(new Grid { Children = { _knobArtFallback } });
        artHost.Children.Add(_knobArtBorder);
        Canvas.SetLeft(artHost, KnobCx - 31);
        Canvas.SetTop(artHost, KnobCy - 31);

        _knobProgressPath = new Path
        {
            StrokeThickness = 3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        _knobProgressPath.SetResourceReference(Shape.StrokeProperty, "AccentBrush");

        _knobHoverScrim = new Border
        {
            Width = 62,
            Height = 62,
            CornerRadius = new CornerRadius(31),
            Background = FreezeHoverScrimFill(),
            Opacity = 0,
            IsHitTestVisible = false,
            Child = _knobHoverGlyph = new TextBlock
            {
                FontFamily = IconFont,
                FontSize = 21,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Text = "\uE768"
            }
        };
        Canvas.SetLeft(_knobHoverScrim, KnobCx - 31);
        Canvas.SetTop(_knobHoverScrim, KnobCy - 31);

        _knobElements.Add(_knobGlow);
        _knobElements.Add(_knobDisc);
        _knobElements.Add(_knobTrackBack);
        _knobElements.Add(_knobProgressTrack);
        _knobElements.Add(artHost);
        _knobElements.Add(_knobRim);
        _knobElements.Add(_knobProgressPath);
        _knobElements.Add(_knobHoverScrim);
    }

    private void BuildDeckCollapsedLayer()
    {
        _deckFrame = new Border
        {
            Width = 304,
            Height = 64,
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(1),
            Background = Brushes.Transparent
        };
        _deckFrame.SetResourceReference(Border.BackgroundProperty, "GlassStrongBrush");
        _deckFrame.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        Canvas.SetLeft(_deckFrame, 16);
        Canvas.SetTop(_deckFrame, 16);

        var grid = new Grid { Margin = new Thickness(10, 0, 8, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Artwork
        _deckArtFallback = new TextBlock
        {
            Text = "\uE768",
            FontFamily = IconFont,
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _deckArtBorder = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(12),
            Background = new LinearGradientBrush(Color.FromRgb(0x3D, 0xAE, 0xE9), Color.FromRgb(0x33, 0xCC, 0xFF), 40),
            VerticalAlignment = VerticalAlignment.Center
        };
        var artGrid = new Grid { Width = 40, Height = 40 };
        artGrid.Children.Add(_deckArtFallback);
        artGrid.Children.Add(_deckArtBorder);
        Grid.SetColumn(artGrid, 0);
        grid.Children.Add(artGrid);

        // Text
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 4, 0) };
        _deckTitle = MakeText("Nothing playing", 12.5, FontWeights.SemiBold, "TextPrimaryBrush", TextWhite);
        _deckArtist = MakeText("Open Goatify to start", 10.5, FontWeights.Normal, "TextSecondaryBrush", TextSoft);
        _deckArtist.Margin = new Thickness(0, 1, 0, 0);
        textStack.Children.Add(_deckTitle);
        textStack.Children.Add(_deckArtist);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // Controls
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var prev = CreateRoundButton(28, "\uE892", "Previous track", 11, "GlassButtonBg", "TextPrimaryBrush", () => _ = SafeAsync(() => _playback.PreviousAsync()));
        var play = CreateRoundButton(34, "\uE768", "Play or pause", 13, "AccentBrush", "OnAccentBrush", () => _ = SafeAsync(() => _playback.PlayPauseAsync()));
        _deckPlayGlyph = play.Content as TextBlock;
        var next = CreateRoundButton(28, "\uE893", "Next track", 11, "GlassButtonBg", "TextPrimaryBrush", () => _ = SafeAsync(() => _playback.NextAsync()));
        _deckVolumeGlyph = new TextBlock { FontFamily = IconFont, FontSize = 12, Text = "\uE767" };
        var vol = CreateRoundButton(28, _deckVolumeGlyph, "Volume · scroll to change, click to mute", 11, "GlassButtonBg", "TextPrimaryBrush", ToggleMute);
        prev.Margin = new Thickness(0, 0, 1, 0);
        play.Margin = new Thickness(2, 0, 2, 0);
        next.Margin = new Thickness(0, 0, 2, 0);
        controls.Children.Add(prev);
        controls.Children.Add(play);
        controls.Children.Add(next);
        controls.Children.Add(vol);
        Grid.SetColumn(controls, 2);
        grid.Children.Add(controls);

        // Hairline progress bar along the bottom edge of the mini deck.
        var deckRoot = new Grid();
        deckRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        deckRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        deckRoot.Children.Add(grid);

        var progressTrack = new Border
        {
            Height = 3,
            Margin = new Thickness(18, 0, 18, 0),
            CornerRadius = new CornerRadius(1.5),
            Background = FaintWhite,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = _deckProgressFill = new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 0
            }
        };
        _deckProgressFill.SetResourceReference(Border.BackgroundProperty, "AccentGradientBrush");
        Grid.SetRow(progressTrack, 1);
        deckRoot.Children.Add(progressTrack);

        _deckFrame.Child = deckRoot;
        _deckCollapsedLayer.Children.Add(_deckFrame);
    }

    private void BuildWheelLayer()
    {
        // Soft accent halo behind the glass.
        var halo = new Ellipse { Width = DiscR * 2 + 22, Height = DiscR * 2 + 22, Opacity = 0.4, IsHitTestVisible = false };
        halo.SetResourceReference(Shape.FillProperty, "AccentGlowBrush");
        Canvas.SetLeft(halo, WheelCx - DiscR - 11);
        Canvas.SetTop(halo, WheelCy - DiscR - 11);
        _wheelLayer.Children.Add(halo);

        // Soft shadow disc.
        _disc = new Ellipse { Width = DiscR * 2, Height = DiscR * 2, IsHitTestVisible = false };
        _disc.SetResourceReference(Shape.FillProperty, "GlassStrongBrush");
        Canvas.SetLeft(_disc, WheelCx - DiscR);
        Canvas.SetTop(_disc, WheelCy - DiscR);

        // Album-coloured aurora inside the glass.
        var ambient = new Ellipse
        {
            Width = DiscR * 2 - 6,
            Height = DiscR * 2 - 6,
            Opacity = 0.24,
            IsHitTestVisible = false
        };
        ambient.SetResourceReference(Shape.FillProperty, "AmbientGradientBrush");
        Canvas.SetLeft(ambient, WheelCx - DiscR + 3);
        Canvas.SetTop(ambient, WheelCy - DiscR + 3);

        // Specular rim.
        var rim = new Ellipse
        {
            Width = DiscR * 2,
            Height = DiscR * 2,
            StrokeThickness = 1.3,
            IsHitTestVisible = false
        };
        rim.SetResourceReference(Shape.StrokeProperty, "GlassBorderBrush");
        Canvas.SetLeft(rim, WheelCx - DiscR);
        Canvas.SetTop(rim, WheelCy - DiscR);

        // Top-left sheen.
        var sheen = new Ellipse
        {
            Width = DiscR * 2 - 20,
            Height = DiscR * 2 - 20,
            IsHitTestVisible = false,
            StrokeThickness = 1,
            Stroke = Freeze(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))
        };
        Canvas.SetLeft(sheen, WheelCx - DiscR + 10);
        Canvas.SetTop(sheen, WheelCy - DiscR + 10);
        // Inner vignette for depth.
        var vignette = new Ellipse { Width = DiscR * 2 - 2, Height = DiscR * 2 - 2, IsHitTestVisible = false };
        var vignetteFill = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0.55),
                new GradientStop(Color.FromArgb(0x4E, 0, 0, 0), 0.86),
                new GradientStop(Color.FromArgb(0x96, 0, 0, 0), 1.0)
            }
        };
        vignetteFill.Freeze();
        vignette.Fill = vignetteFill;
        Canvas.SetLeft(vignette, WheelCx - DiscR + 1);
        Canvas.SetTop(vignette, WheelCy - DiscR + 1);

        // Accent rim that picks up the theme color.
        var accentRim = new Ellipse
        {
            Width = DiscR * 2 - 1.5,
            Height = DiscR * 2 - 1.5,
            StrokeThickness = 1.4,
            IsHitTestVisible = false
        };
        accentRim.SetResourceReference(Shape.StrokeProperty, "AccentEdgeBrush");
        Canvas.SetLeft(accentRim, WheelCx - DiscR + 0.75);
        Canvas.SetTop(accentRim, WheelCy - DiscR + 0.75);

        _wheelLayer.Children.Add(_disc);
        _wheelLayer.Children.Add(ambient);
        _wheelLayer.Children.Add(vignette);
        _wheelLayer.Children.Add(rim);
        _wheelLayer.Children.Add(accentRim);
        _wheelLayer.Children.Add(sheen);

        // Seek track + arc.
        var seekTrack = new Ellipse
        {
            Width = SeekR * 2,
            Height = SeekR * 2,
            Stroke = VeryFaintWhite,
            StrokeThickness = 4,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(seekTrack, WheelCx - SeekR);
        Canvas.SetTop(seekTrack, WheelCy - SeekR);
        _wheelLayer.Children.Add(seekTrack);

        // Soft glow under the played arc.
        _seekGlow = new Path
        {
            StrokeThickness = 10,
            Opacity = 0.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        _seekGlow.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        _wheelLayer.Children.Add(_seekGlow);

        _seekPath = new Path
        {
            StrokeThickness = 4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        _seekPath.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        _wheelLayer.Children.Add(_seekPath);

        _seekThumbHalo = new Ellipse { Width = 22, Height = 22, IsHitTestVisible = false, Opacity = 0.3 };
        _seekThumbHalo.SetResourceReference(Shape.FillProperty, "AccentBrush");
        _wheelLayer.Children.Add(_seekThumbHalo);

        _seekThumb = new Ellipse { Width = 12, Height = 12, Fill = Brushes.White, IsHitTestVisible = false };
        _wheelLayer.Children.Add(_seekThumb);

        // Volume track (270 deg arc with a bottom gap) + arc.
        var volumeTrack = new Path
        {
            Data = BuildArc(WheelCx, WheelCy, VolumeR, 225, 270),
            Stroke = FaintWhite,
            StrokeThickness = 9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        _wheelLayer.Children.Add(volumeTrack);

        // Soft glow under the volume arc.
        _volumeGlow = new Path
        {
            StrokeThickness = 17,
            Opacity = 0.16,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        _volumeGlow.SetResourceReference(Shape.StrokeProperty, "SecondaryAccentBrush");
        _wheelLayer.Children.Add(_volumeGlow);

        _volumePath = new Path
        {
            StrokeThickness = 9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        _volumePath.SetResourceReference(Shape.StrokeProperty, "SecondaryGradientBrush");
        _wheelLayer.Children.Add(_volumePath);

        _volumeThumbHalo = new Ellipse { Width = 26, Height = 26, IsHitTestVisible = false, Opacity = 0.3 };
        _volumeThumbHalo.SetResourceReference(Shape.FillProperty, "SecondaryAccentBrush");
        _wheelLayer.Children.Add(_volumeThumbHalo);

        _volumeThumb = new Ellipse { Width = 14, Height = 14, Fill = Brushes.White, IsHitTestVisible = false };
        _wheelLayer.Children.Add(_volumeThumb);

        // Quick actions ring.
        _wheelLayer.Children.Add(_quickLayer);
        _quickGuideRing = new Ellipse { Stroke = VeryFaintWhite, StrokeThickness = 1, Fill = Brushes.Transparent, IsHitTestVisible = false };
        _quickLayer.Children.Add(_quickGuideRing);
        BuildQuickButtons();

        // Transport buttons.
        _prevButton = CreateRoundButton(52, "\uE892", "Previous track", 19, "GlassButtonBg", "TextPrimaryBrush",
            () => _ = SafeAsync(() => _playback.PreviousAsync()));
        Canvas.SetLeft(_prevButton, WheelCx - TransportR - 26);
        Canvas.SetTop(_prevButton, WheelCy - 26);
        _wheelLayer.Children.Add(_prevButton);

        _nextButton = CreateRoundButton(52, "\uE893", "Next track", 19, "GlassButtonBg", "TextPrimaryBrush",
            () => _ = SafeAsync(() => _playback.NextAsync()));
        Canvas.SetLeft(_nextButton, WheelCx + TransportR - 26);
        Canvas.SetTop(_nextButton, WheelCy - 26);
        _wheelLayer.Children.Add(_nextButton);

        // Accent ring around the play/pause puck.
        _centerRing = new Ellipse
        {
            Width = 104,
            Height = 104,
            StrokeThickness = 1.5,
            Fill = Brushes.Transparent,
            Opacity = 0.35,
            IsHitTestVisible = false
        };
        _centerRing.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        Canvas.SetLeft(_centerRing, WheelCx - 52);
        Canvas.SetTop(_centerRing, WheelCy - 52);
        _wheelLayer.Children.Add(_centerRing);

        // Centre play/pause puck.
        _centerButton = CreateRoundButton(88, "\uE768", "Play or pause", 30, "AccentGradientBrush", "OnAccentBrush",
            () => _ = SafeAsync(() => _playback.PlayPauseAsync()));
        _centerButton.BorderBrush = FaintWhite;
        _centerButton.BorderThickness = new Thickness(1.2);
        _centerGlyph = _centerButton.Content as TextBlock;
        Canvas.SetLeft(_centerButton, WheelCx - 44);
        Canvas.SetTop(_centerButton, WheelCy - 44);
        _wheelLayer.Children.Add(_centerButton);

        // Volume / mute readout in the bottom gap of the volume arc.
        _volumeCenterGlyph = new TextBlock
        {
            FontFamily = IconFont,
            FontSize = 11,
            Text = "\uE767",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        _volumeCenterGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _volumeReadoutText = new TextBlock
        {
            Text = "70%",
            FontFamily = MonoFont,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        _volumeReadoutText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var volPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        volPanel.Children.Add(_volumeCenterGlyph);
        volPanel.Children.Add(_volumeReadoutText);
        _volumeCenterButton = CreatePillButton(74, 24, 12, "GlassButtonBg", volPanel);
        _volumeCenterButton.ToolTip = "Volume · scroll to change · click to mute";
        AutomationProperties.SetName(_volumeCenterButton, "Volume and mute");
        _volumeCenterButton.Click += (_, _) => ToggleMute();
        Canvas.SetLeft(_volumeCenterButton, WheelCx - 37);
        Canvas.SetTop(_volumeCenterButton, WheelCy + 118);
        _wheelLayer.Children.Add(_volumeCenterButton);

        // Bottom caption pill.
        _captionArtFallback = new TextBlock
        {
            Text = "\uE768",
            FontFamily = IconFont,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _captionArt = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = new LinearGradientBrush(Color.FromRgb(0x3D, 0xAE, 0xE9), Color.FromRgb(0x33, 0xCC, 0xFF), 40)
        };
        var capArtGrid = new Grid { Width = 34, Height = 34, VerticalAlignment = VerticalAlignment.Center };
        capArtGrid.Children.Add(_captionArtFallback);
        capArtGrid.Children.Add(_captionArt);

        _captionTitle = MakeText("Nothing playing", 12.5, FontWeights.SemiBold, "TextPrimaryBrush", TextWhite);
        _captionArtist = MakeText("Log in to start", 10.5, FontWeights.Normal, "TextSecondaryBrush", TextSoft);
        _captionArtist.Margin = new Thickness(0, 1, 0, 0);
        var capText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 6, 0) };
        capText.Children.Add(_captionTitle);
        capText.Children.Add(_captionArtist);

        _captionTime = new TextBlock
        {
            Text = "0:00",
            FontFamily = MonoFont,
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _captionTime.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

        var capGrid = new Grid { Margin = new Thickness(8, 0, 12, 0) };
        capGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        capGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        capGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(capArtGrid, 0);
        Grid.SetColumn(capText, 1);
        Grid.SetColumn(_captionTime, 2);
        capGrid.Children.Add(capArtGrid);
        capGrid.Children.Add(capText);
        capGrid.Children.Add(_captionTime);

        _captionFrame = new Border
        {
            Width = 292,
            Height = 50,
            CornerRadius = new CornerRadius(25),
            BorderThickness = new Thickness(1),
            Child = capGrid
        };
        _captionFrame.SetResourceReference(Border.BackgroundProperty, "GlassStrongBrush");
        _captionFrame.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        Canvas.SetLeft(_captionFrame, (WheelWidth - 292) / 2);
        Canvas.SetTop(_captionFrame, 338);
        _wheelLayer.Children.Add(_captionFrame);
    }

    private void BuildDeckExpandedLayer()
    {
        _deckExpandedFrame = new Border
        {
            Width = 336,
            Height = 124,
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(1)
        };
        _deckExpandedFrame.SetResourceReference(Border.BackgroundProperty, "GlassStrongBrush");
        _deckExpandedFrame.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        Canvas.SetLeft(_deckExpandedFrame, 16);
        Canvas.SetTop(_deckExpandedFrame, 16);

        var root = new Grid { Margin = new Thickness(12, 9, 12, 8) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });

        var main = new Grid();
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _deckExpandedArtFallback = new TextBlock
        {
            Text = "\uE768",
            FontFamily = IconFont,
            FontSize = 17,
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _deckExpandedArt = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(14),
            Background = new LinearGradientBrush(Color.FromRgb(0x3D, 0xAE, 0xE9), Color.FromRgb(0x33, 0xCC, 0xFF), 40),
            VerticalAlignment = VerticalAlignment.Center
        };
        var artGrid = new Grid { Width = 48, Height = 48, VerticalAlignment = VerticalAlignment.Top };
        artGrid.Children.Add(_deckExpandedArtFallback);
        artGrid.Children.Add(_deckExpandedArt);
        Grid.SetColumn(artGrid, 0);
        main.Children.Add(artGrid);

        var middle = new StackPanel { Margin = new Thickness(10, 2, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        _deckExpandedTitle = MakeText("Nothing playing", 13, FontWeights.SemiBold, "TextPrimaryBrush", TextWhite);
        _deckExpandedArtist = MakeText("Log in to start", 11, FontWeights.Normal, "TextSecondaryBrush", TextSoft);
        _deckExpandedArtist.Margin = new Thickness(0, 1, 0, 0);
        var seekRow = new Grid { Height = 16, Margin = new Thickness(0, 6, 0, 0) };
        seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        _deckExpandedPosition = new TextBlock { Text = "0:00", FontFamily = MonoFont, FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center };
        _deckExpandedPosition.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        _deckExpandedTime = new TextBlock { Text = "0:00", FontFamily = MonoFont, FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        _deckExpandedTime.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        _deckSeekSlider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Margin = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false
        };
        try
        {
            if (TryFindResource("WidgetSeekSliderStyle") is Style sliderStyle) _deckSeekSlider.Style = sliderStyle;
        }
        catch { }
        _deckSeekSlider.ValueChanged += DeckSeekSlider_ValueChanged;
        _deckSeekSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(DeckSeekDragStarted), true);
        _deckSeekSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(DeckSeekDragCompleted), true);
        _deckSeekSlider.AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(DeckSeekPointerDown), true);
        _deckSeekSlider.AddHandler(PreviewMouseUpEvent, new MouseButtonEventHandler(DeckSeekPointerUp), true);
        Grid.SetColumn(_deckExpandedPosition, 0);
        Grid.SetColumn(_deckSeekSlider, 1);
        Grid.SetColumn(_deckExpandedTime, 2);
        seekRow.Children.Add(_deckExpandedPosition);
        seekRow.Children.Add(_deckSeekSlider);
        seekRow.Children.Add(_deckExpandedTime);
        middle.Children.Add(_deckExpandedTitle);
        middle.Children.Add(_deckExpandedArtist);
        middle.Children.Add(seekRow);
        Grid.SetColumn(middle, 1);
        main.Children.Add(middle);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 0, 0) };
        var prev = CreateRoundButton(28, "\uE892", "Previous track", 11, "GlassButtonBg", "TextPrimaryBrush", () => _ = SafeAsync(() => _playback.PreviousAsync()));
        var play = CreateRoundButton(34, "\uE768", "Play or pause", 13, "AccentBrush", "OnAccentBrush", () => _ = SafeAsync(() => _playback.PlayPauseAsync()));
        _deckExpandedPlayGlyph = play.Content as TextBlock;
        var next = CreateRoundButton(28, "\uE893", "Next track", 11, "GlassButtonBg", "TextPrimaryBrush", () => _ = SafeAsync(() => _playback.NextAsync()));
        play.Margin = new Thickness(2, 0, 2, 0);
        transport.Children.Add(prev);
        transport.Children.Add(play);
        transport.Children.Add(next);
        Grid.SetColumn(transport, 2);
        main.Children.Add(transport);

        Grid.SetRow(main, 0);
        root.Children.Add(main);

        // Quick controls row.
        var quickRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        AddDeckQuick(quickRow, "shuffle", "\uE8B1", "Shuffle", () => _ = SafeAsync(() => _playback.SetShuffleAsync(!_player.IsShuffleOn)));
        AddDeckQuick(quickRow, "like", "\uEB51", "Save to Liked Songs", OnLike);
        AddDeckQuick(quickRow, "repeat", "\uE8EE", "Repeat", OnRepeat);
        quickRow.Children.Add(new Border
        {
            Width = 1,
            Height = 14,
            Background = FaintWhite,
            Margin = new Thickness(5, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        });
        AddDeckQuick(quickRow, "open", "\uE80F", "Open Goatify", () => OpenMainRequested?.Invoke(this, EventArgs.Empty));
        AddDeckQuick(quickRow, "pin", "\uE718", "Keep open", TogglePin);
        AddDeckQuick(quickRow, "lock", "\uE72E", "Lock widgets", () => _settings.Update(s => s.WidgetsLocked = !s.WidgetsLocked));
        AddDeckQuick(quickRow, "hide", "\uE8BB", "Hide wheel", HideWheel);
        AddDeckQuick(quickRow, "collapse", "\uE70E", "Collapse", () => Collapse());
        Grid.SetRow(quickRow, 1);
        root.Children.Add(quickRow);

        _deckExpandedFrame.Child = root;
        _deckExpandedLayer.Children.Add(_deckExpandedFrame);
    }

    private void AddDeckQuick(Panel row, string id, string glyph, string tooltip, Action action)
    {
        var button = CreateRoundButton(26, glyph, tooltip, 10.5, "GlassButtonBg", "TextPrimaryBrush", action);
        button.Margin = new Thickness(2, 0, 2, 0);
        button.Tag = id;
        var glyphBlock = (TextBlock)button.Content;
        _deckQuickButtons.Add(button);
        _deckQuickGlyphs.Add(glyphBlock);
        row.Children.Add(button);
    }

    private void BuildQuickButtons()
    {
        var defs = new (string Id, string Glyph, string Tip, double Angle)[]
        {
            ("shuffle", "\uE8B1", "Shuffle", 22.5),
            ("like", "\uEB51", "Save to Liked Songs", 67.5),
            ("repeat", "\uE8EE", "Repeat", 112.5),
            ("hide", "\uE8BB", "Hide wheel", 157.5),
            ("lock", "\uE72E", "Lock widgets", 202.5),
            ("pin", "\uE718", "Keep open", 247.5),
            ("open", "\uE80F", "Open Goatify", 292.5),
            ("mute", "\uE767", "Mute or unmute", 337.5),
        };

        foreach (var def in defs)
        {
            var id = def.Id;
            var button = CreateRoundButton(34, def.Glyph, def.Tip, 13.5, "GlassButtonBg", "TextPrimaryBrush", () => OnQuickAction(id));
            button.Tag = id;
            AutomationProperties.SetName(button, def.Tip);
            var chipText = new TextBlock
            {
                Text = def.Id switch
                {
                    "open" => "Open",
                    "mute" => "Mute",
                    "pin" => "Pin",
                    "lock" => "Lock",
                    _ => char.ToUpperInvariant(def.Id[0]) + def.Id[1..]
                },
                FontFamily = UiFont,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false
            };
            chipText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var chipFill = new SolidColorBrush(Color.FromArgb(0xA6, 0x06, 0x0A, 0x12));
            chipFill.Freeze();
            var chip = new Border
            {
                Width = 56,
                CornerRadius = new CornerRadius(8),
                Background = chipFill,
                BorderBrush = FaintWhite,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 2, 4, 2),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = chipText
            };
            _quickButtons.Add(new QuickButton(id, button, chip, def.Angle));
            _quickLayer.Children.Add(button);
            _quickLayer.Children.Add(chip);
        }
    }

    // -----------------------------------------------------------------
    // Style / layout / options
    // -----------------------------------------------------------------

    private void ApplyStyleVisuals()
    {
        if (_quickLayer == null) return;

        var ring = _style == "ring";
        var orb = _style == "orb";
        var deck = _style == "deck";
        var quickSize = _largeTargets ? 40 : 34;
        var quickFont = _largeTargets ? 15 : 13.5;
        var quickR = _largeTargets ? 101 : 106;

        if (_quickGuideRing != null)
        {
            _quickGuideRing.Visibility = deck ? Visibility.Collapsed : Visibility.Visible;
            _quickGuideRing.Width = quickR * 2;
            _quickGuideRing.Height = quickR * 2;
            Canvas.SetLeft(_quickGuideRing, WheelCx - quickR);
            Canvas.SetTop(_quickGuideRing, WheelCy - quickR);
        }

        foreach (var qb in _quickButtons)
        {
            var visible = !deck && qb.Id switch
            {
                "shuffle" or "repeat" or "pin" or "lock" => !orb,
                "like" or "hide" or "open" or "mute" => true,
                _ => true
            };

            qb.Button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            qb.Button.Width = quickSize;
            qb.Button.Height = quickSize;
            if (qb.Button.Content is TextBlock tb) tb.FontSize = quickFont;

            // Orb dial: four actions sit on the diagonals like compass points.
            double angle = orb
                ? qb.Id switch
                {
                    "like" => 45,
                    "mute" => 135,
                    "hide" => 225,
                    "open" => 315,
                    _ => qb.Angle
                }
                : qb.Angle;
            var cx = WheelCx + quickR * Math.Sin(angle * Math.PI / 180.0);
            var cy = WheelCy - quickR * Math.Cos(angle * Math.PI / 180.0);
            Canvas.SetLeft(qb.Button, cx - quickSize / 2);
            Canvas.SetTop(qb.Button, cy - quickSize / 2);

            if (qb.LabelChip != null)
            {
                qb.LabelChip.Visibility = visible && ring ? Visibility.Visible : Visibility.Collapsed;
                // Labels for the two lower buttons sit above the button so they clear the volume readout.
                var labelAbove = !orb && (Math.Abs(qb.Angle - 157.5) < 0.1 || Math.Abs(qb.Angle - 202.5) < 0.1);
                Canvas.SetLeft(qb.LabelChip, cx - 28);
                Canvas.SetTop(qb.LabelChip, labelAbove ? cy - quickSize / 2 - 24 : cy + quickSize / 2 + 4);
            }
        }

        // Per-style arc weights: Orb uses a slim seek ring, Command Ring a bolder one.
        if (_seekPath != null) _seekPath.StrokeThickness = orb ? 3 : ring ? 5 : 4;
        if (_seekGlow != null) _seekGlow.StrokeThickness = (_seekPath?.StrokeThickness ?? 4) + 6;
        if (_knobGlow != null) _knobGlow.Opacity = _reduceEffects ? 0 : orb ? 0.68 : ring ? 0.34 : 0.5;

        if (_knobHoverGlyph != null) _knobHoverGlyph.FontSize = _largeTargets ? 24 : 21;
        UpdateLayerSizes();
    }

    private void UpdateLayerSizes()
    {
        _quickLayer.Width = WheelWidth;
        _quickLayer.Height = WheelHeight;
    }

    private void ApplyCollapsedLayout()
    {
        _expanded = false;
        if (_style == "deck")
        {
            Width = DeckCollapsedWidth;
            Height = DeckCollapsedHeight;
            _deckCollapsedLayer.Visibility = Visibility.Visible;
            _knobLayer.Visibility = Visibility.Collapsed;
        }
        else
        {
            Width = KnobWidth;
            Height = KnobHeight;
            _knobLayer.Visibility = Visibility.Visible;
            _deckCollapsedLayer.Visibility = Visibility.Collapsed;
        }
        _wheelLayer.Visibility = Visibility.Collapsed;
        _deckExpandedLayer.Visibility = Visibility.Collapsed;
        PositionCollapsed();
    }

    private void PositionCollapsed()
    {
        if (_expanded || _closed) return;
        var work = SystemParameters.WorkArea;
        var (left, top) = ClampToRect(_anchorLeft, _anchorTop, Width, Height, work);
        if (Math.Abs(left - Left) > 0.1) Left = left;
        if (Math.Abs(top - Top) > 0.1) Top = top;
        _anchorLeft = left;
        _anchorTop = top;
    }

    private void Expand()
    {
        if (_expanded || _closed) return;
        _collapseTimer.Stop();
        _expandTimer.Stop();

        double left, top;
        var work = SystemParameters.WorkArea;
        if (_style == "deck")
        {
            Width = DeckExpandedWidth;
            Height = DeckExpandedHeight;
            left = _anchorLeft + DeckCollapsedWidth / 2 - DeckExpandedWidth / 2;
            top = _anchorTop + DeckCollapsedHeight / 2 - DeckExpandedHeight / 2;
            _deckExpandedLayer.Visibility = Visibility.Visible;
            _deckCollapsedLayer.Visibility = Visibility.Collapsed;
            _knobLayer.Visibility = Visibility.Collapsed;
            _wheelLayer.Visibility = Visibility.Collapsed;
            AnimateLayerIn(_deckExpandedLayer, 0.5, 0.5);
        }
        else
        {
            Width = WheelWidth;
            Height = WheelHeight;
            left = _anchorLeft + KnobCx - WheelCx;
            top = _anchorTop + KnobCy - WheelCy;
            _wheelLayer.Visibility = Visibility.Visible;
            _knobLayer.Visibility = Visibility.Collapsed;
            _deckCollapsedLayer.Visibility = Visibility.Collapsed;
            _deckExpandedLayer.Visibility = Visibility.Collapsed;
            AnimateLayerIn(_wheelLayer, WheelCx / WheelWidth, WheelCy / WheelHeight);
        }

        (left, top) = ClampToRect(left, top, Width, Height, work);
        Left = left;
        Top = top;
        _expanded = true;
        _expandedAtUtc = DateTime.UtcNow;
        RefreshVisuals();
    }

    private void Collapse(bool skipAnimation = false)
    {
        if (!_expanded) return;
        _collapseTimer.Stop();
        _expandTimer.Stop();
        if (_arcDrag != ArcDragMode.None) EndArcDrag(commit: true);
        _deckSeeking = false;
        _deckPointerSeeking = false;
        _expanded = false;

        if (skipAnimation) return;

        if (_style == "deck")
        {
            Width = DeckCollapsedWidth;
            Height = DeckCollapsedHeight;
            _deckCollapsedLayer.Visibility = Visibility.Visible;
            _deckExpandedLayer.Visibility = Visibility.Collapsed;
            AnimateLayerIn(_deckCollapsedLayer, 0.5, 0.5);
        }
        else
        {
            Width = KnobWidth;
            Height = KnobHeight;
            _knobLayer.Visibility = Visibility.Visible;
            _wheelLayer.Visibility = Visibility.Collapsed;
            AnimateLayerIn(_knobLayer, KnobCx / KnobWidth, KnobCy / KnobHeight);
        }
        PositionCollapsed();
        RefreshVisuals();
    }

    private static (double Left, double Top) ClampToRect(double left, double top, double width, double height, Rect rect)
    {
        var maxLeft = rect.Right - width;
        var maxTop = rect.Bottom - height;
        if (maxLeft < rect.Left) maxLeft = rect.Left;
        if (maxTop < rect.Top) maxTop = rect.Top;
        if (double.IsNaN(left) || double.IsInfinity(left)) left = rect.Left;
        if (double.IsNaN(top) || double.IsInfinity(top)) top = rect.Top;
        return (Math.Clamp(left, rect.Left, maxLeft), Math.Clamp(top, rect.Top, maxTop));
    }

    private void ApplyEffects()
    {
        if (_disc != null) _disc.Effect = _reduceEffects ? null : MakeShadow(34, 8, 0.5);
        if (_knobDisc != null) _knobDisc.Effect = _reduceEffects ? null : MakeShadow(20, 5, 0.5);
        if (_knobRim != null) _knobRim.Effect = null;
        if (_captionFrame != null) _captionFrame.Effect = _reduceEffects ? null : MakeShadow(22, 6, 0.42);
        if (_deckFrame != null) _deckFrame.Effect = _reduceEffects ? null : MakeShadow(24, 6, 0.45);
        if (_deckExpandedFrame != null) _deckExpandedFrame.Effect = _reduceEffects ? null : MakeShadow(28, 7, 0.46);
        if (_centerButton != null)
        {
            if (_reduceEffects)
            {
                _centerButton.Effect = null;
            }
            else
            {
                var accent = Application.Current?.TryFindResource("AccentBrush") as SolidColorBrush;
                _centerButton.Effect = new DropShadowEffect
                {
                    BlurRadius = 26,
                    ShadowDepth = 0,
                    Opacity = 0.42,
                    Color = accent?.Color ?? Color.FromRgb(0x3D, 0xAE, 0xE9),
                    RenderingBias = RenderingBias.Performance
                };
            }
        }
    }

    private static DropShadowEffect MakeShadow(double blur, double depth, double opacity) => new()
    {
        BlurRadius = blur,
        ShadowDepth = depth,
        Direction = 270,
        Opacity = opacity,
        Color = Colors.Black,
        RenderingBias = RenderingBias.Performance
    };

    /// <summary>Fades the play glyph scrim in on the collapsed knob and fades it out on leave.</summary>
    private void UpdateKnobHover(bool animate)
    {
        if (_knobHoverScrim == null) return;
        var show = _pointerInside && !_expanded && _style != "deck";
        if (animate && _knobHoverTarget == show) return;
        _knobHoverTarget = show;
        if (!animate || _reduceEffects || _settings.Settings.ReducedMotion)
        {
            _knobHoverScrim.BeginAnimation(UIElement.OpacityProperty, null);
            _knobHoverScrim.Opacity = show ? 1 : 0;
            return;
        }
        _knobHoverScrim.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>Soft pop-in for a layer that just became visible (skipped when effects are reduced).</summary>
    private void AnimateLayerIn(FrameworkElement layer, double originX, double originY)
    {
        layer.BeginAnimation(UIElement.OpacityProperty, null);
        if (_reduceEffects || _settings.Settings.ReducedMotion)
        {
            layer.Opacity = 1;
            layer.RenderTransform = Transform.Identity;
            return;
        }
        var scale = new ScaleTransform(0.94, 0.94);
        layer.RenderTransformOrigin = new Point(originX, originY);
        layer.RenderTransform = scale;
        layer.Opacity = 0;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(170);
        layer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
    }

    private static Brush FreezeHoverScrimFill()
    {
        var brush = new RadialGradientBrush(Color.FromArgb(0xE0, 0x00, 0x00, 0x00), Color.FromArgb(0xA6, 0x00, 0x00, 0x00))
        {
            RadiusX = 0.72,
            RadiusY = 0.72,
            GradientOrigin = new Point(0.5, 0.42),
            Center = new Point(0.5, 0.5)
        };
        brush.Freeze();
        return brush;
    }

    // -----------------------------------------------------------------
    // Player synchronisation
    // -----------------------------------------------------------------

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed || !IsVisible) return;

        // One tick changes position, progress and text together. Refresh once per UI pass.
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_closed && IsVisible) RefreshVisuals();
        }));
    }

    private void RefreshVisuals(bool forceArt = false)
    {
        if (_closed) return;

        // Artwork (only rebuild brushes when the ImageSource changes).
        var art = _player.AlbumArt;
        if (forceArt || !ReferenceEquals(art, _lastArt))
        {
            _lastArt = art;
            ApplyArtBrush(_knobArtBorder, _knobArtFallback, art);
            ApplyArtBrush(_deckArtBorder, _deckArtFallback, art);
            ApplyArtBrush(_captionArt, _captionArtFallback, art);
            ApplyArtBrush(_deckExpandedArt, _deckExpandedArtFallback, art);
        }

        var hasTrack = _player.HasTrack;
        var isPlaying = _player.IsPlaying;
        var playGlyph = isPlaying ? "\uE769" : "\uE768";
        var shuffleOn = _player.IsShuffleOn;
        var repeat = _player.Repeat;
        var volume = _player.VolumePercent ?? _previewVolume;
        if (_arcDrag != ArcDragMode.Volume) _previewVolume = volume;
        var progress = _player.Progress;
        var positionText = _player.PositionText;
        var durationText = _player.DurationText;

        // ---------------- Collapsed knob (wheel, orb and ring styles) ----------------
        if (_style != "deck" && _knobProgressTrack != null)
        {
            _knobProgressTrack.Stroke = _showProgress ? FaintWhite : TransparentBrush;
            _knobProgressPath.StrokeThickness = _showProgress ? 3 : 0;
            UpdateKnobHover(animate: true);
            _knobHoverGlyph.Text = playGlyph;
            if (_knobProgressPath != null)
            {
                var sweep = _showProgress ? progress * 359.6 : 0;
                // Only rebuild the arc geometry when the sweep really moved.
                if (forceArt || Math.Abs(sweep - _lastKnobSweep) > 0.1)
                {
                    _lastKnobSweep = sweep;
                    _knobProgressPath.Visibility = sweep > 0.2 ? Visibility.Visible : Visibility.Collapsed;
                    _knobProgressPath.Data = sweep > 0.2 ? BuildArc(KnobCx, KnobCy, KnobRingR, 0, sweep) : null;
                }
            }
        }

        // ---------------- Collapsed deck ----------------
        if (_style == "deck" && _deckTitle != null)
        {
            _deckTitle.Text = hasTrack ? _player.Title : "Nothing playing";
            _deckArtist.Text = hasTrack ? _player.Artist : "Log in to start";
            _deckPlayGlyph.Text = playGlyph;
            _deckVolumeGlyph.Text = volume <= 0 ? "\uE74F" : "\uE767";
            _deckPlayGlyph.Opacity = hasTrack ? 1 : 0.55;
            if (_deckProgressFill != null)
            {
                _deckProgressFill.Width = Math.Clamp(hasTrack ? progress : 0, 0, 1) * 268;
                _deckProgressFill.Opacity = hasTrack ? 1 : 0;
            }
        }

        // ---------------- Expanded wheel ----------------
        if (_style != "deck" && _centerGlyph != null) _centerGlyph.Text = playGlyph;
        if (_style != "deck" && _captionTitle != null)
        {
            _captionTitle.Text = hasTrack ? _player.Title : "Nothing playing";
            _captionArtist.Text = hasTrack ? _player.Artist : "Log in to start";
            _captionTime.Text = hasTrack ? $"{positionText} / {durationText}" : "";
        }

        var seekMs = _arcDrag == ArcDragMode.Seek ? _previewSeekMs : _player.PositionMs;
        var seekProgress = _arcDrag == ArcDragMode.Seek && _player.DurationMs > 0
            ? Math.Clamp(_previewSeekMs / (double)_player.DurationMs, 0, 1)
            : progress;
        if (_style != "deck" && _arcDrag == ArcDragMode.Seek && _durationTextForScrub() is { } scrubText) _captionTime.Text = scrubText;

        if (_style != "deck" && _seekPath != null && _seekThumb != null)
        {
            var showSeek = _showProgress && hasTrack;
            if (showSeek)
            {
                var sweep = Math.Max(0.01, seekProgress * 359.7);
                if (forceArt || Math.Abs(sweep - _lastSeekSweep) > 0.1)
                {
                    _lastSeekSweep = sweep;
                    var arcVisible = seekProgress > 0.0005 ? Visibility.Visible : Visibility.Collapsed;
                    _seekPath.Visibility = arcVisible;
                    _seekPath.Data = BuildArc(WheelCx, WheelCy, SeekR, 0, sweep);
                    if (_seekGlow != null)
                    {
                        _seekGlow.Visibility = arcVisible;
                        _seekGlow.Data = _seekPath.Data;
                    }
                }
                var p = Polar(WheelCx, WheelCy, SeekR, seekProgress * 360);
                _seekThumb.Visibility = Visibility.Visible;
                Canvas.SetLeft(_seekThumb, p.X - _seekThumb!.Width / 2);
                Canvas.SetTop(_seekThumb, p.Y - _seekThumb.Height / 2);
                if (_seekThumbHalo != null)
                {
                    _seekThumbHalo.Visibility = Visibility.Visible;
                    Canvas.SetLeft(_seekThumbHalo, p.X - _seekThumbHalo.Width / 2);
                    Canvas.SetTop(_seekThumbHalo, p.Y - _seekThumbHalo.Height / 2);
                }
            }
            else
            {
                _seekPath.Visibility = Visibility.Collapsed;
                _seekThumb.Visibility = Visibility.Collapsed;
                if (_seekGlow != null) _seekGlow.Visibility = Visibility.Collapsed;
                if (_seekThumbHalo != null) _seekThumbHalo.Visibility = Visibility.Collapsed;
            }
        }

        var volumePercent = _arcDrag == ArcDragMode.Volume ? _volumeDragPercent : Math.Clamp(volume, 0, 100);
        if (_style != "deck" && _volumePath != null && _volumeThumb != null)
        {
            var sweep = Math.Max(0.01, volumePercent / 100.0 * 270.0);
            if (forceArt || Math.Abs(sweep - _lastVolumeSweep) > 0.1)
            {
                _lastVolumeSweep = sweep;
                var arcVisible = volumePercent > 0.2 ? Visibility.Visible : Visibility.Collapsed;
                _volumePath.Visibility = arcVisible;
                _volumePath.Data = BuildArc(WheelCx, WheelCy, VolumeR, 225, sweep);
                if (_volumeGlow != null)
                {
                    _volumeGlow.Visibility = arcVisible;
                    _volumeGlow.Data = _volumePath.Data;
                }
            }
            var p = Polar(WheelCx, WheelCy, VolumeR, 225 + 270 * volumePercent / 100.0);
            _volumeThumb.Visibility = Visibility.Visible;
            Canvas.SetLeft(_volumeThumb, p.X - _volumeThumb!.Width / 2);
            Canvas.SetTop(_volumeThumb, p.Y - _volumeThumb.Height / 2);
            if (_volumeThumbHalo != null)
            {
                _volumeThumbHalo.Visibility = Visibility.Visible;
                Canvas.SetLeft(_volumeThumbHalo, p.X - _volumeThumbHalo.Width / 2);
                Canvas.SetTop(_volumeThumbHalo, p.Y - _volumeThumbHalo.Height / 2);
            }
        }
        if (_style != "deck" && _volumeReadoutText != null) _volumeReadoutText.Text = $"{Math.Round(volumePercent):0}%";
        if (_style != "deck" && _volumeCenterGlyph != null) _volumeCenterGlyph.Text = volumePercent <= 0.5 && _arcDrag != ArcDragMode.Volume ? "\uE74F" : "\uE767";

        // Play/pause enabled states.
        if (_style != "deck" && _centerButton != null) _centerButton.IsEnabled = hasTrack || _player.Source != "none";
        if (_style != "deck" && _prevButton != null) _prevButton.IsEnabled = hasTrack;
        if (_style != "deck" && _nextButton != null) _nextButton.IsEnabled = hasTrack;

        // Quick action states.
        if (_style != "deck") foreach (var qb in _quickButtons)
        {
            switch (qb.Id)
            {
                case "shuffle":
                    SetToggle(qb.Button, shuffleOn);
                    qb.Button.ToolTip = shuffleOn ? "Shuffle on" : "Shuffle off";
                    AutomationProperties.SetName(qb.Button, shuffleOn ? "Shuffle on" : "Shuffle off");
                    break;
                case "repeat":
                    SetToggle(qb.Button, repeat != RepeatMode.Off);
                    if (qb.Button.Content is TextBlock rt) rt.Text = repeat == RepeatMode.Track ? "\uE8ED" : "\uE8EE";
                    qb.Button.ToolTip = repeat switch
                    {
                        RepeatMode.Track => "Repeat this track",
                        RepeatMode.Context => "Repeat playlist or album",
                        _ => "Repeat off"
                    };
                    AutomationProperties.SetName(qb.Button, qb.Button.ToolTip?.ToString() ?? "Repeat");
                    break;
                case "like":
                    SetToggle(qb.Button, _player.IsSaved);
                    if (qb.Button.Content is TextBlock lt) lt.Text = _player.IsSaved ? "\uEB52" : "\uEB51";
                    qb.Button.IsEnabled = _player.CanLike;
                    qb.Button.ToolTip = _player.IsSaved ? "Remove from Liked Songs" : "Save to Liked Songs";
                    AutomationProperties.SetName(qb.Button, qb.Button.ToolTip?.ToString() ?? "Like");
                    break;
                case "pin":
                    SetToggle(qb.Button, _pinned);
                    qb.Button.ToolTip = _pinned ? "Unpin (collapse when pointer leaves)" : "Keep wheel open";
                    break;
                case "lock":
                    SetToggle(qb.Button, _locked);
                    if (qb.Button.Content is TextBlock lk) lk.Text = _locked ? "\uE785" : "\uE72E";
                    qb.Button.ToolTip = _locked ? "Unlock widgets" : "Lock widgets in place";
                    break;
                case "hide":
                    qb.Button.IsEnabled = !_locked;
                    qb.Button.ToolTip = _locked ? "Unlock widgets to hide" : "Hide this wheel";
                    break;
                case "mute":
                    SetToggle(qb.Button, volumePercent <= 0.5);
                    if (qb.Button.Content is TextBlock mt) mt.Text = volumePercent <= 0.5 ? "\uE74F" : "\uE767";
                    qb.Button.ToolTip = volumePercent <= 0.5 ? "Unmute" : "Mute";
                    break;
            }
        }

        // Deck expanded quick action states.
        if (_style == "deck") for (var i = 0; i < _deckQuickButtons.Count; i++)
        {
            var button = _deckQuickButtons[i];
            var glyph = _deckQuickGlyphs[i];
            switch (button.Tag as string)
            {
                case "shuffle":
                    SetToggle(button, shuffleOn);
                    break;
                case "like":
                    SetToggle(button, _player.IsSaved);
                    glyph.Text = _player.IsSaved ? "\uEB52" : "\uEB51";
                    button.IsEnabled = _player.CanLike;
                    break;
                case "repeat":
                    SetToggle(button, repeat != RepeatMode.Off);
                    glyph.Text = repeat == RepeatMode.Track ? "\uE8ED" : "\uE8EE";
                    break;
                case "pin":
                    SetToggle(button, _pinned);
                    button.Opacity = _pinned ? 1 : 0.9;
                    break;
                case "lock":
                    SetToggle(button, _locked);
                    glyph.Text = _locked ? "\uE785" : "\uE72E";
                    break;
                case "hide":
                    button.IsEnabled = !_locked;
                    break;
            }
        }

        // Expanded deck text + slider.
        if (_style == "deck" && _deckExpandedTitle != null)
        {
            _deckExpandedTitle.Text = hasTrack ? _player.Title : "Nothing playing";
            _deckExpandedArtist.Text = hasTrack ? _player.Artist : "Log in to start";
            _deckExpandedPlayGlyph.Text = playGlyph;
            _deckExpandedTime.Text = durationText;
            _deckExpandedPosition.Text = _deckSeeking && _deckSeekSlider != null && _player.DurationMs > 0
                ? TimeUtil.Format((int)Math.Round(Math.Clamp(_deckSeekSlider.Value, 0, 1) * _player.DurationMs))
                : positionText;
            if (_deckSeekSlider != null)
            {
                _deckSeekSlider.IsEnabled = _player.CanSeek;
                if (!_deckSeeking)
                {
                    _suppressSlider = true;
                    _deckSeekSlider.Value = hasTrack && _player.DurationMs > 0 ? Math.Clamp(_player.Progress, 0, 1) : 0;
                    _suppressSlider = false;
                }
            }
        }
    }

    private string? _durationTextForScrub()
    {
        if (_arcDrag != ArcDragMode.Seek || _player.DurationMs <= 0) return null;
        return $"{TimeUtil.Format(_previewSeekMs)} / {_player.DurationText}";
    }

    private void SetToggle(Button button, bool active)
    {
        // Setting a resource reference again invalidates the button, so only do it on a state change.
        if (_toggleStates.TryGetValue(button, out var was) && was == active) return;
        _toggleStates[button] = active;
        button.SetResourceReference(Control.ForegroundProperty, active ? "AccentBrush" : "TextPrimaryBrush");
        button.BorderThickness = new Thickness(active ? 1.4 : 1);
    }

    private static void ApplyArtBrush(Border? border, TextBlock? fallback, ImageSource? art)
    {
        if (border == null) return;
        if (art == null)
        {
            if (border.Background is ImageBrush) border.Background = Brushes.Transparent;
            if (fallback != null) fallback.Visibility = Visibility.Visible;
            return;
        }

        var brush = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
        border.Background = brush;
        if (fallback != null) fallback.Visibility = Visibility.Collapsed;
    }

    private void OnQuickAction(string id)
    {
        switch (id)
        {
            case "shuffle":
                _ = SafeAsync(() => _playback.SetShuffleAsync(!_player.IsShuffleOn));
                break;
            case "like":
                OnLike();
                break;
            case "repeat":
                OnRepeat();
                break;
            case "hide":
                HideWheel();
                break;
            case "lock":
                _settings.Update(s => s.WidgetsLocked = !s.WidgetsLocked);
                break;
            case "pin":
                TogglePin();
                break;
            case "open":
                OpenMainRequested?.Invoke(this, EventArgs.Empty);
                break;
            case "mute":
                ToggleMute();
                break;
        }
    }

    private void OnLike()
    {
        if (_player.CanLike) _ = SafeAsync(() => _playback.ToggleSavedAsync());
    }

    private void OnRepeat()
    {
        var next = _player.Repeat switch
        {
            RepeatMode.Off => RepeatMode.Context,
            RepeatMode.Context => RepeatMode.Track,
            _ => RepeatMode.Off
        };
        _ = SafeAsync(() => _playback.SetRepeatAsync(next));
    }

    private void TogglePin()
    {
        _pinned = !_pinned;
        if (!_pinned && _expanded && !_pointerInside) ScheduleCollapse();
        RefreshVisuals();
    }

    private void HideWheel()
    {
        if (_locked) return;
        _settings.Update(s => s.ShowControlWheel = false);
    }

    private void ToggleMute()
    {
        var current = _arcDrag == ArcDragMode.Volume ? (int)Math.Round(_volumeDragPercent) : (_player.VolumePercent ?? _previewVolume);
        int target;
        if (current > 0)
        {
            _muteRestoreVolume = current;
            target = 0;
        }
        else
        {
            target = Math.Clamp(_muteRestoreVolume > 0 ? _muteRestoreVolume : 60, 0, 100);
        }
        _previewVolume = target;
        _player.UpdateVolume(target);
        _ = SafeAsync(() => _playback.SetVolumeAsync(target));
    }

    private static async Task SafeAsync(Func<Task> action)
    {
        try { await action(); }
        catch { /* PlaybackService reports errors through its own events. */ }
    }

    private static async Task SafeAsync(Action action)
    {
        try { action(); await Task.CompletedTask; }
        catch { }
    }

    // -----------------------------------------------------------------
    // Pointer interaction
    // -----------------------------------------------------------------

    private void OnMouseEnterWindow(object sender, MouseEventArgs e)
    {
        _pointerInside = true;
        _collapseTimer.Stop();
        if (!_expanded && _hoverExpand && !_pinned)
        {
            _expandTimer.Stop();
            _expandTimer.Start();
        }
        UpdateKnobHover(animate: true);
    }

    private void OnMouseLeaveWindow(object sender, MouseEventArgs e)
    {
        _pointerInside = false;
        _expandTimer.Stop();
        UpdateKnobHover(animate: true);
        if (_expanded && !_pinned) ScheduleCollapse();
    }

    private void ScheduleCollapse()
    {
        if (_closed || !_expanded) return;
        _collapseTimer.Stop();
        _collapseTimer.Start();
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_closed) return;

        // A fast second click on the knob right after it expanded should open Goatify,
        // not hit the play/pause puck that now sits under the pointer.
        if (_expanded && e.ClickCount >= 2 &&
            (DateTime.UtcNow - _expandedAtUtc).TotalMilliseconds < Math.Max(350, WidgetNative.GetDoubleClickTime()))
        {
            if (_arcDrag != ArcDragMode.None) EndArcDrag(commit: false);
            OpenMainRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (_expanded && _style != "deck")
        {
            // Real buttons (centre puck, transport, quick actions, volume readout) handle their own clicks.
            if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;
            var pos = e.GetPosition(_wheelLayer);
            if (TryArcAt(pos, out var mode))
            {
                e.Handled = true;
                BeginArcDrag(mode, pos);
                return;
            }
            return;
        }

        if (_expanded) return; // expanded deck: buttons and slider handle input

        if (_locked) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

        if (e.LeftButton != MouseButtonState.Pressed) return;

        _expandTimer.Stop();
        _collapseTimer.Stop();
        _pressActive = true;
        _isDragging = false;
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _dragStartCursorPx = WidgetNative.GetCursorScreenPixels();
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_closed) return;

        if (_arcDrag != ArcDragMode.None)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndArcDrag(commit: true);
                return;
            }
            UpdateArcDrag(e.GetPosition(_wheelLayer));
            e.Handled = true;
            return;
        }

        if (!_pressActive || _locked || _expanded) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(save: _isDragging);
            return;
        }

        var cursor = WidgetNative.GetCursorScreenPixels();
        var dpi = VisualTreeHelper.GetDpi(this);
        var dx = (cursor.X - _dragStartCursorPx.X) / dpi.DpiScaleX;
        var dy = (cursor.Y - _dragStartCursorPx.Y) / dpi.DpiScaleY;

        if (!_isDragging)
        {
            var thresholdX = SystemParameters.MinimumHorizontalDragDistance;
            var thresholdY = SystemParameters.MinimumVerticalDragDistance;
            if (Math.Abs(dx) < thresholdX && Math.Abs(dy) < thresholdY) return;
            _isDragging = true;
            _expandTimer.Stop();
            if (!IsMouseCaptured)
            {
                try { CaptureMouse(); } catch { }
            }
        }

        var work = SystemParameters.WorkArea;
        var (left, top) = ClampToRect(_dragStartLeft + dx, _dragStartTop + dy, Width, Height, work);
        Left = left;
        Top = top;
        _anchorLeft = left;
        _anchorTop = top;
        e.Handled = true;
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_closed) return;

        if (_arcDrag != ArcDragMode.None)
        {
            EndArcDrag(commit: true);
            e.Handled = true;
            return;
        }

        if (!_pressActive) return;
        var wasDragging = _isDragging;
        EndDrag(save: wasDragging);
        if (wasDragging)
        {
            e.Handled = true;
            return;
        }

        // A simple click on the collapsed knob / deck expands it.
        if (!_expanded && !_locked)
        {
            Expand();
            _collapseTimer.Stop();
            if (!_pinned && _hoverExpand && !_pointerInside) ScheduleCollapse();
        }
    }

    private void EndDrag(bool save)
    {
        var wasDragging = _isDragging;
        _isDragging = false;
        _pressActive = false;
        if (IsMouseCaptured)
        {
            try { ReleaseMouseCapture(); } catch { }
        }
        if (save && wasDragging) SaveAnchor();
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_arcDrag != ArcDragMode.None)
        {
            EndArcDrag(commit: true);
            return;
        }
        if (_isDragging || _pressActive)
        {
            var wasDragging = _isDragging;
            _isDragging = false;
            _pressActive = false;
            if (wasDragging) SaveAnchor();
        }
    }

    private void SaveAnchor()
    {
        var left = Math.Round(_anchorLeft);
        var top = Math.Round(_anchorTop);
        const string key = "ControlWheel";
        if (_settings.Settings.WidgetPositions.TryGetValue(key, out var existing) &&
            Math.Abs(existing.Left - left) < 0.5 && Math.Abs(existing.Top - top) < 0.5)
        {
            return;
        }

        _settings.Update(s =>
        {
            s.WidgetPositions ??= new Dictionary<string, WidgetPosition>();
            s.WidgetPositions[key] = new WidgetPosition { Left = left, Top = top };
        });
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_closed) return;
        var current = _arcDrag == ArcDragMode.Volume
            ? (int)Math.Round(_volumeDragPercent)
            : (_player.VolumePercent ?? _previewVolume);
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 3;
        var target = Math.Clamp(current + (e.Delta > 0 ? step : -step), 0, 100);
        _previewVolume = target;
        _player.UpdateVolume(target);
        if (target > 0) _muteRestoreVolume = target;
        _ = SafeAsync(() => _playback.SetVolumeAsync(target));
        RefreshVisuals();
        e.Handled = true;
    }

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        var current = source;
        while (current != null)
        {
            if (current is ButtonBase or Thumb or Slider) return true;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    // -----------------------------------------------------------------
    // Arc dragging (volume + seek)
    // -----------------------------------------------------------------

    private static bool TryArcAt(Point p, out ArcDragMode mode)
    {
        var dx = p.X - WheelCx;
        var dy = p.Y - WheelCy;
        var r = Math.Sqrt(dx * dx + dy * dy);
        if (r >= 137 && r <= 160)
        {
            mode = ArcDragMode.Volume;
            return true;
        }
        if (r >= 123 && r <= 136.5)
        {
            mode = ArcDragMode.Seek;
            return true;
        }
        mode = ArcDragMode.None;
        return false;
    }

    private void BeginArcDrag(ArcDragMode mode, Point pos)
    {
        if (mode == ArcDragMode.Seek && !_player.HasTrack)
        {
            mode = ArcDragMode.Volume;
        }
        _arcDrag = mode;
        _collapseTimer.Stop();
        try { CaptureMouse(); } catch { }
        UpdateArcDrag(pos, initial: true);
    }

    private void UpdateArcDrag(Point pos, bool initial = false)
    {
        if (_arcDrag == ArcDragMode.None) return;
        var angle = AngleFromTop(pos);

        if (_arcDrag == ArcDragMode.Volume)
        {
            var rel = (angle - 225 + 360) % 360;
            if (rel > 270)
            {
                rel = rel < 315 ? 270 : 0;
            }
            var percent = Math.Clamp(rel / 270.0 * 100.0, 0, 100);
            _volumeDragPercent = percent;
            _previewVolume = (int)Math.Round(percent);
            if (_previewVolume > 0) _muteRestoreVolume = _previewVolume;
            var now = DateTime.UtcNow;
            if (initial || (now - _lastVolumeDispatchUtc).TotalMilliseconds > 110)
            {
                _lastVolumeDispatchUtc = now;
                _player.UpdateVolume(_previewVolume);
                _ = SafeAsync(() => _playback.SetVolumeAsync(_previewVolume));
            }
            RefreshVisuals();
            return;
        }

        if (_arcDrag == ArcDragMode.Seek && _player.DurationMs > 0)
        {
            var progress = Math.Clamp(angle / 360.0, 0, 1);
            _previewSeekMs = (int)Math.Round(progress * _player.DurationMs);
            RefreshVisuals();
        }
    }

    private void EndArcDrag(bool commit)
    {
        var mode = _arcDrag;
        if (mode == ArcDragMode.None) return;
        _arcDrag = ArcDragMode.None;
        if (IsMouseCaptured)
        {
            try { ReleaseMouseCapture(); } catch { }
        }

        if (mode == ArcDragMode.Volume && commit)
        {
            var target = Math.Clamp((int)Math.Round(_volumeDragPercent), 0, 100);
            _previewVolume = target;
            _player.UpdateVolume(target);
            _ = SafeAsync(() => _playback.SetVolumeAsync(target));
        }
        else if (mode == ArcDragMode.Seek && commit && _player.DurationMs > 0)
        {
            var target = Math.Clamp(_previewSeekMs, 0, _player.DurationMs);
            _player.SetPosition(target);
            _ = SafeAsync(() => _playback.SeekAsync(target));
        }

        RefreshVisuals();
        if (_expanded && !_pinned && !_pointerInside) ScheduleCollapse();
    }

    private static double AngleFromTop(Point p)
    {
        var deg = Math.Atan2(p.X - WheelCx, -(p.Y - WheelCy)) * 180.0 / Math.PI;
        return (deg + 360.0) % 360.0;
    }

    // -----------------------------------------------------------------
    // Deck slider seeking
    // -----------------------------------------------------------------

    private void DeckSeekPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (_deckSeekSlider == null || !_deckSeekSlider.IsEnabled) return;
        _deckSeeking = true;
        _deckPointerSeeking = true;
    }

    private void DeckSeekPointerUp(object sender, MouseButtonEventArgs e)
    {
        if (_deckPointerSeeking) CommitDeckSeek();
    }

    private void DeckSeekDragStarted(object sender, DragStartedEventArgs e)
    {
        if (_deckSeekSlider == null || !_deckSeekSlider.IsEnabled) return;
        _deckSeeking = true;
        _deckPointerSeeking = true;
    }

    private void DeckSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        CommitDeckSeek();
    }

    private void DeckSeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSlider) return;
        if (_deckSeeking && _player.DurationMs > 0 && _deckExpandedPosition != null)
        {
            _deckExpandedPosition.Text = TimeUtil.Format((int)Math.Round(Math.Clamp(_deckSeekSlider?.Value ?? 0, 0, 1) * _player.DurationMs));
        }
    }

    private void CommitDeckSeek()
    {
        if (!_deckSeeking)
        {
            _deckPointerSeeking = false;
            return;
        }
        _deckSeeking = false;
        _deckPointerSeeking = false;
        if (_deckSeekSlider == null || _player.DurationMs <= 0) return;
        var target = (int)Math.Round(Math.Clamp(_deckSeekSlider.Value, 0, 1) * _player.DurationMs);
        _player.SetPosition(target);
        _ = SafeAsync(() => _playback.SeekAsync(target));
        RefreshVisuals();
    }

    // -----------------------------------------------------------------
    // Right-click menu
    // -----------------------------------------------------------------

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try
        {
            var menu = BuildContextMenu();
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            _menuOpen = true;
            _collapseTimer.Stop();
            menu.Closed += (_, _) =>
            {
                _menuOpen = false;
                if (_expanded && !_pinned && !_pointerInside) ScheduleCollapse();
            };
            menu.IsOpen = true;
        }
        catch
        {
            _menuOpen = false;
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = this,
            Placement = PlacementMode.MousePoint,
            StaysOpen = false
        };
        try
        {
            var styles = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Goatify;component/Views/Widgets/WidgetStyles.xaml", UriKind.Absolute)
            };
            menu.Resources.MergedDictionaries.Add(styles);
            if (styles["WidgetContextMenuStyle"] is Style menuStyle) menu.Style = menuStyle;
        }
        catch { }

        menu.Items.Add(MakeItem("Open Goatify", () => OpenMainRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(MakeItem(_expanded ? "Collapse wheel" : "Expand wheel", () =>
        {
            if (_expanded) Collapse(); else Expand();
        }));
        menu.Items.Add(MakeItem("Keep wheel open", TogglePin, isChecked: _pinned));

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem(_player.IsPlaying ? "Pause" : "Play", () => _ = SafeAsync(() => _playback.PlayPauseAsync()), enabled: _player.HasTrack || _player.Source != "none"));
        menu.Items.Add(MakeItem("Next track", () => _ = SafeAsync(() => _playback.NextAsync()), enabled: _player.HasTrack));
        menu.Items.Add(MakeItem("Previous track", () => _ = SafeAsync(() => _playback.PreviousAsync()), enabled: _player.HasTrack));
        menu.Items.Add(MakeItem("Volume +10%", () => AdjustVolume(+10)));
        menu.Items.Add(MakeItem("Volume -10%", () => AdjustVolume(-10)));
        if (_player.CanLike)
        {
            menu.Items.Add(MakeItem(_player.IsSaved ? "Remove from Liked Songs" : "Save to Liked Songs", OnLike));
        }

        menu.Items.Add(new Separator());
        AddStyleItem(menu, "Wheel style · Goatify Wheel", "wheel");
        AddStyleItem(menu, "Wheel style · Orb dial", "orb");
        AddStyleItem(menu, "Wheel style · Command ring", "ring");
        AddStyleItem(menu, "Wheel style · Mini deck", "deck");

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Lock widgets in place", () => _settings.Update(s => s.WidgetsLocked = !s.WidgetsLocked), isChecked: _locked));
        menu.Items.Add(MakeItem("Hide this wheel", HideWheel, enabled: !_locked));
        return menu;
    }

    private void AddStyleItem(ContextMenu menu, string header, string style)
    {
        menu.Items.Add(MakeItem(header, () =>
        {
            _settings.Update(s => s.WheelStyle = style);
        }, isChecked: string.Equals(_style, style, StringComparison.OrdinalIgnoreCase)));
    }

    private void AdjustVolume(int delta)
    {
        var current = _player.VolumePercent ?? _previewVolume;
        var target = Math.Clamp(current + delta, 0, 100);
        _previewVolume = target;
        if (target > 0) _muteRestoreVolume = target;
        _player.UpdateVolume(target);
        _ = SafeAsync(() => _playback.SetVolumeAsync(target));
        RefreshVisuals();
    }

    private static MenuItem MakeItem(string header, Action onClick, bool isChecked = false, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = header,
            IsChecked = isChecked,
            IsEnabled = enabled
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    // -----------------------------------------------------------------
    // Geometry / drawing / control factories
    // -----------------------------------------------------------------

    private static Point Polar(double cx, double cy, double radius, double angleFromTopDeg)
    {
        var rad = (angleFromTopDeg - 90) * Math.PI / 180.0;
        return new Point(cx + radius * Math.Cos(rad), cy + radius * Math.Sin(rad));
    }

    private static Geometry BuildArc(double cx, double cy, double radius, double startFromTopDeg, double sweepDeg)
    {
        sweepDeg = Math.Clamp(sweepDeg, 0.01, 359.7);
        var start = Polar(cx, cy, radius, startFromTopDeg);
        var end = Polar(cx, cy, radius, startFromTopDeg + sweepDeg);
        var figure = new PathFigure
        {
            StartPoint = start,
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new ArcSegment
        {
            Point = end,
            Size = new Size(radius, radius),
            RotationAngle = 0,
            IsLargeArc = sweepDeg > 180,
            SweepDirection = SweepDirection.Clockwise
        });
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(figure.StartPoint, isFilled: false, isClosed: false);
            ctx.ArcTo(end, new Size(radius, radius), 0, sweepDeg > 180, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush freezeAccentFallback() => Freeze(Color.FromRgb(0x3D, 0xAE, 0xE9));

    private static FontFamily ResolveFont(string key, string fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is FontFamily family) return family;
        }
        catch { }
        return new FontFamily(fallback);
    }

    private static TextBlock MakeText(string text, double fontSize, FontWeight weight, string resourceKey, Brush fallback)
    {
        var block = new TextBlock
        {
            Text = text,
            FontFamily = UiFont,
            FontSize = fontSize,
            FontWeight = weight,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = fallback
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, resourceKey);
        return block;
    }

    private static ControlTemplate BuildRoundTemplate(CornerRadius radius)
    {
        var grid = new FrameworkElementFactory(typeof(Grid));

        var bg = new FrameworkElementFactory(typeof(Border), "Bg");
        bg.SetValue(Border.CornerRadiusProperty, radius);
        bg.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bg.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bg.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        // Keep the visual background hit-testable: it is the click surface for the button.
        bg.SetValue(UIElement.IsHitTestVisibleProperty, true);

        var overlay = new FrameworkElementFactory(typeof(Border), "Overlay");
        overlay.SetValue(Border.CornerRadiusProperty, radius);
        overlay.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        overlay.SetValue(UIElement.IsHitTestVisibleProperty, false);

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(ContentPresenter.RecognizesAccessKeyProperty, false);
        cp.SetValue(TextElement.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        cp.SetValue(TextElement.FontFamilyProperty, new TemplateBindingExtension(Control.FontFamilyProperty));
        cp.SetValue(TextElement.FontSizeProperty, new TemplateBindingExtension(Control.FontSizeProperty));

        grid.AppendChild(bg);
        grid.AppendChild(overlay);
        grid.AppendChild(cp);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = grid };

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, HoverOverlay, "Overlay"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, PressOverlay, "Overlay"));
        template.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.36));
        template.Triggers.Add(disabled);

        return template;
    }

    private Button CreateRoundButton(double size, object content, string tooltip, double fontSize, string backgroundKey, string foregroundKey, Action onClick)
    {
        var button = new Button
        {
            Width = size,
            Height = size,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = TransparentBrush,
            BorderBrush = FaintWhite,
            BorderThickness = new Thickness(1),
            Foreground = TextWhite,
            FontFamily = IconFont,
            FontSize = fontSize,
            Cursor = Cursors.Hand,
            Focusable = false,
            IsTabStop = false,
            ToolTip = tooltip,
            Template = BuildRoundTemplate(new CornerRadius(size / 2))
        };
        button.SetResourceReference(Control.BackgroundProperty, backgroundKey);
        button.SetResourceReference(Control.ForegroundProperty, foregroundKey);
        button.SetResourceReference(Control.BorderBrushProperty, "GlassBorderBrush");
        if (content is string glyph)
        {
            content = new TextBlock
            {
                Text = glyph,
                FontFamily = IconFont,
                FontSize = fontSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
        }
        button.Content = content;
        button.Click += (_, _) => onClick();
        return button;
    }

    private Button CreatePillButton(double width, double height, double cornerRadius, string backgroundKey, object content)
    {
        var button = new Button
        {
            Width = width,
            Height = height,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = TransparentBrush,
            BorderBrush = FaintWhite,
            BorderThickness = new Thickness(1),
            Foreground = TextWhite,
            Cursor = Cursors.Hand,
            Focusable = false,
            IsTabStop = false,
            Template = BuildRoundTemplate(new CornerRadius(cornerRadius)),
            Content = content
        };
        button.SetResourceReference(Control.BackgroundProperty, backgroundKey);
        button.SetResourceReference(Control.BorderBrushProperty, "GlassBorderBrush");
        return button;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _expandTimer.Stop();
        _collapseTimer.Stop();
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _settings.Changed -= OnSettingsChanged;
    }
}
