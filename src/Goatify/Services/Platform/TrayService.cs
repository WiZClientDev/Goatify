using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Goatify.Services.Platform;

public sealed class WidgetToggleEventArgs : EventArgs
{
    public WidgetToggleEventArgs(WidgetKind kind, bool enabled)
    {
        Kind = kind;
        Enabled = enabled;
    }

    public WidgetKind Kind { get; }
    public bool Enabled { get; }
}

/// <summary>System tray icon with a compact, dark menu for quick playback and widget control.</summary>
public sealed class TrayService : IDisposable
{
    private Forms.NotifyIcon? _notifyIcon;
    private Forms.ContextMenuStrip? _menu;
    private Forms.ToolStripMenuItem? _nowPlayingItem;
    private Forms.ToolStripMenuItem? _playPauseItem;
    private Forms.ToolStripMenuItem? _wheelItem;
    private Forms.ToolStripMenuItem? _pillItem;
    private Forms.ToolStripMenuItem? _barItem;
    private Forms.ToolStripMenuItem? _cardItem;
    private Forms.ToolStripMenuItem? _lockItem;
    private Drawing.Icon? _icon;
    private Drawing.Font? _regularFont;
    private Drawing.Font? _boldFont;

    private Dispatcher? _dispatcher;
    private bool _initialized;
    private bool _disposed;

    private bool _isPlaying;
    private string _lastTitle = "";
    private string _lastArtist = "";
    private string _lastPlaybackLabel = "";
    private string _lastTooltip = "";

    public event EventHandler? ShowRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? PlayPauseRequested;
    public event EventHandler? NextRequested;
    public event EventHandler? PreviousRequested;
    public event EventHandler<WidgetToggleEventArgs>? WidgetToggleRequested;
    public event EventHandler? LockWidgetsToggleRequested;

    /// <summary>Backward-compatible overload used by older callers.</summary>
    public void Initialize(bool widgetPill, bool widgetBar, bool widgetCard, bool widgetsLocked, bool isPlaying)
        => Initialize(widgetWheel: false, widgetPill, widgetBar, widgetCard, widgetsLocked, isPlaying);

    public void Initialize(bool widgetWheel, bool widgetPill, bool widgetBar, bool widgetCard, bool widgetsLocked, bool isPlaying)
    {
        if (_initialized || _disposed) return;
        RunOnUi(() =>
        {
            if (_initialized || _disposed) return;
            _dispatcher = Dispatcher.CurrentDispatcher;
            _isPlaying = isPlaying;

            _regularFont = new Drawing.Font("Segoe UI", 9.5f, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Point);
            _boldFont = new Drawing.Font("Segoe UI", 9.5f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Point);

            _menu = new Forms.ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                ShowImageMargin = false,
                ShowCheckMargin = true,
                BackColor = DarkMenuRenderer.Background,
                ForeColor = DarkMenuRenderer.Text,
                Font = _regularFont,
                Padding = new Forms.Padding(4, 6, 4, 6)
            };

            _nowPlayingItem = new Forms.ToolStripMenuItem("Nothing playing")
            {
                Enabled = false,
                Font = _boldFont
            };
            _menu.Items.Add(_nowPlayingItem);
            _menu.Items.Add(new Forms.ToolStripSeparator());

            var openItem = new Forms.ToolStripMenuItem("Open Goatify") { Font = _boldFont };
            openItem.Click += (_, _) => Raise(ShowRequested);
            _menu.Items.Add(openItem);

            _playPauseItem = new Forms.ToolStripMenuItem(isPlaying ? "Pause" : "Play");
            _playPauseItem.Click += (_, _) => Raise(PlayPauseRequested);
            _menu.Items.Add(_playPauseItem);
            _lastPlaybackLabel = _playPauseItem.Text;

            var nextItem = new Forms.ToolStripMenuItem("Next track");
            nextItem.Click += (_, _) => Raise(NextRequested);
            _menu.Items.Add(nextItem);

            var previousItem = new Forms.ToolStripMenuItem("Previous track");
            previousItem.Click += (_, _) => Raise(PreviousRequested);
            _menu.Items.Add(previousItem);

            _menu.Items.Add(new Forms.ToolStripSeparator());

            _wheelItem = CreateCheckable("Control wheel (desktop dial)", WidgetKind.ControlWheel);
            _pillItem = CreateCheckable("Mini pill widget", WidgetKind.Pill);
            _barItem = CreateCheckable("Compact bar widget", WidgetKind.CompactBar);
            _cardItem = CreateCheckable("Album card widget", WidgetKind.AlbumCard);
            _menu.Items.Add(_wheelItem);
            _menu.Items.Add(_pillItem);
            _menu.Items.Add(_barItem);
            _menu.Items.Add(_cardItem);

            _lockItem = new Forms.ToolStripMenuItem("Lock widgets in place");
            _lockItem.Click += (_, _) => Raise(LockWidgetsToggleRequested);
            _menu.Items.Add(_lockItem);

            _menu.Items.Add(new Forms.ToolStripSeparator());

            var quitItem = new Forms.ToolStripMenuItem("Quit Goatify");
            quitItem.Click += (_, _) => Raise(ExitRequested);
            _menu.Items.Add(quitItem);

            SetChecked(_wheelItem, widgetWheel);
            SetChecked(_pillItem, widgetPill);
            SetChecked(_barItem, widgetBar);
            SetChecked(_cardItem, widgetCard);
            SetChecked(_lockItem, widgetsLocked);

            _icon = LoadAppIcon();
            _notifyIcon = new Forms.NotifyIcon
            {
                Icon = _icon,
                Text = "Goatify — glass Spotify client",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _lastTooltip = _notifyIcon.Text;
            _notifyIcon.MouseClick += OnNotifyIconMouseClick;
            _initialized = true;
        });
    }

    private Forms.ToolStripMenuItem CreateCheckable(string text, WidgetKind kind)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) =>
        {
            if (_disposed) return;
            item.Checked = !item.Checked;
            try
            {
                WidgetToggleRequested?.Invoke(this, new WidgetToggleEventArgs(kind, item.Checked));
            }
            catch (Exception ex)
            {
                Log.Warn("Tray widget toggle handler failed", ex);
            }
        };
        return item;
    }

    private void OnNotifyIconMouseClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left) Raise(ShowRequested);
    }

    private void Raise(EventHandler? handler)
    {
        if (_disposed) return;
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Warn("Tray event handler failed", ex);
        }
    }

    public void UpdatePlayback(bool isPlaying, string title, string artist)
    {
        if (_disposed) return;
        RunOnUi(() =>
        {
            if (_disposed || !_initialized) return;

            _isPlaying = isPlaying;
            title ??= "";
            artist ??= "";

            if (_playPauseItem != null)
            {
                var label = isPlaying ? "Pause" : "Play";
                if (label != _lastPlaybackLabel)
                {
                    _playPauseItem.Text = label;
                    _lastPlaybackLabel = label;
                }
            }

            if (title == _lastTitle && artist == _lastArtist) return;
            _lastTitle = title;
            _lastArtist = artist;

            string header;
            if (string.IsNullOrWhiteSpace(title))
            {
                header = "Nothing playing";
            }
            else if (string.IsNullOrWhiteSpace(artist))
            {
                header = Truncate(title.Trim(), 36);
            }
            else
            {
                header = Truncate($"{title.Trim()} — {artist.Trim()}", 36);
            }
            if (_nowPlayingItem != null) _nowPlayingItem.Text = header;

            var tooltip = string.IsNullOrWhiteSpace(title)
                ? "Goatify — glass Spotify client"
                : Truncate($"Goatify · {title.Trim()} — {(string.IsNullOrWhiteSpace(artist) ? "Spotify" : artist.Trim())}", 63);
            if (_notifyIcon != null && tooltip != _lastTooltip)
            {
                _notifyIcon.Text = tooltip;
                _lastTooltip = tooltip;
            }
        });
    }

    /// <summary>Backward-compatible overload used by older callers.</summary>
    public void UpdateWidgets(bool pill, bool bar, bool card, bool locked)
        => UpdateWidgets(wheel: false, pill, bar, card, locked);

    public void UpdateWidgets(bool wheel, bool pill, bool bar, bool card, bool locked)
    {
        if (_disposed) return;
        RunOnUi(() =>
        {
            if (_disposed || !_initialized) return;
            SetChecked(_wheelItem, wheel);
            SetChecked(_pillItem, pill);
            SetChecked(_barItem, bar);
            SetChecked(_cardItem, card);
            SetChecked(_lockItem, locked);
        });
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed) return;
        RunOnUi(() =>
        {
            if (_disposed || _notifyIcon == null) return;
            try
            {
                _notifyIcon.BalloonTipTitle = Truncate(title ?? "Goatify", 63);
                _notifyIcon.BalloonTipText = Truncate(message ?? "", 250);
                _notifyIcon.BalloonTipIcon = Forms.ToolTipIcon.None;
                _notifyIcon.ShowBalloonTip(4000);
            }
            catch (Exception ex)
            {
                Log.Warn("Tray balloon failed", ex);
            }
        });
    }

    private static void SetChecked(Forms.ToolStripMenuItem? item, bool value)
    {
        if (item != null && item.Checked != value) item.Checked = value;
    }

    private static Drawing.Icon LoadAppIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                var extracted = Drawing.Icon.ExtractAssociatedIcon(path);
                if (extracted != null) return extracted;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Could not load tray icon from executable", ex);
        }

        try
        {
            return (Drawing.Icon)Drawing.SystemIcons.Application.Clone();
        }
        catch
        {
            return Drawing.SystemIcons.Application;
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text;
        if (maxLength <= 1) return text[..Math.Max(0, maxLength)];
        return text[..(maxLength - 1)].TrimEnd() + "…";
    }

    private void RunOnUi(Action action)
    {
        var dispatcher = _dispatcher ?? System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        try
        {
            dispatcher.BeginInvoke(action);
        }
        catch
        {
            // Dispatcher is shutting down.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        void Cleanup()
        {
            if (_notifyIcon != null)
            {
                try
                {
                    _notifyIcon.MouseClick -= OnNotifyIconMouseClick;
                    _notifyIcon.Visible = false;
                    _notifyIcon.ContextMenuStrip = null;
                    _notifyIcon.Dispose();
                }
                catch
                {
                    // Ignore tray cleanup errors during shutdown.
                }
                _notifyIcon = null;
            }
            if (_menu != null)
            {
                try { _menu.Dispose(); } catch { }
                _menu = null;
            }
            if (_icon != null)
            {
                try { _icon.Dispose(); } catch { }
                _icon = null;
            }
            if (_regularFont != null)
            {
                try { _regularFont.Dispose(); } catch { }
                _regularFont = null;
            }
            if (_boldFont != null)
            {
                try { _boldFont.Dispose(); } catch { }
                _boldFont = null;
            }
            _nowPlayingItem = null;
            _playPauseItem = null;
            _pillItem = null;
            _barItem = null;
            _cardItem = null;
            _lockItem = null;
            _initialized = false;
        }

        var dispatcher = _dispatcher ?? System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            Cleanup();
        }
        else
        {
            try { dispatcher.Invoke(Cleanup); } catch { Cleanup(); }
        }
    }

    /// <summary>Dark renderer so the tray menu matches Goatify instead of the default light system menu.</summary>
    private sealed class DarkMenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        public static readonly Drawing.Color Background = Drawing.Color.FromArgb(20, 25, 39);
        public static readonly Drawing.Color Text = Drawing.Color.FromArgb(245, 247, 252);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(35, 43, 66);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(52, 60, 84);
        private static readonly Drawing.Color Separator = Drawing.Color.FromArgb(42, 49, 68);
        private static readonly Drawing.Color DisabledText = Drawing.Color.FromArgb(138, 148, 170);
        private static readonly Drawing.Color CheckColor = Drawing.Color.FromArgb(177, 146, 255);

        public DarkMenuRenderer() : base(new DarkColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var brush = new Drawing.SolidBrush(Background);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new Drawing.Pen(Border, 1f);
            var rect = new Drawing.Rectangle(0, 0, Math.Max(0, e.AffectedBounds.Width - 1), Math.Max(0, e.AffectedBounds.Height - 1));
            e.Graphics.DrawRectangle(pen, rect);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var rect = new Drawing.Rectangle(4, 1, Math.Max(0, e.Item.Width - 8), Math.Max(0, e.Item.Height - 2));
            using var brush = new Drawing.SolidBrush(Hover);
            e.Graphics.FillRectangle(brush, rect);
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Text : DisabledText;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            var y = e.Item.Height / 2;
            using var pen = new Drawing.Pen(Separator, 1f);
            e.Graphics.DrawLine(pen, 10, y, Math.Max(10, e.Item.Width - 10), y);
        }

        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            if (r.Width <= 0 || r.Height <= 0)
                r = new Drawing.Rectangle(8, Math.Max(2, e.Item.Height / 2 - 8), 16, 16);

            var oldMode = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Drawing.Pen(CheckColor, 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            float cx = r.Left + r.Width / 2f;
            float cy = r.Top + r.Height / 2f;
            float s = Math.Min(r.Width, r.Height);
            e.Graphics.DrawLines(pen, new[]
            {
                new Drawing.PointF(cx - s * 0.28f, cy + s * 0.02f),
                new Drawing.PointF(cx - s * 0.06f, cy + s * 0.24f),
                new Drawing.PointF(cx + s * 0.30f, cy - s * 0.24f)
            });
            e.Graphics.SmoothingMode = oldMode;
        }

        private sealed class DarkColorTable : Forms.ProfessionalColorTable
        {
            public override Drawing.Color ToolStripDropDownBackground => Background;
            public override Drawing.Color MenuBorder => Border;
            public override Drawing.Color MenuItemBorder => Hover;
            public override Drawing.Color MenuItemSelected => Hover;
            public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
            public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
            public override Drawing.Color MenuItemPressedGradientBegin => Hover;
            public override Drawing.Color MenuItemPressedGradientEnd => Hover;
            public override Drawing.Color SeparatorDark => Separator;
            public override Drawing.Color SeparatorLight => Separator;
            public override Drawing.Color ImageMarginGradientBegin => Background;
            public override Drawing.Color ImageMarginGradientMiddle => Background;
            public override Drawing.Color ImageMarginGradientEnd => Background;
            public override Drawing.Color CheckBackground => Background;
            public override Drawing.Color CheckSelectedBackground => Hover;
            public override Drawing.Color CheckPressedBackground => Hover;
        }
    }
}
