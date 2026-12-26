using System.Drawing.Text;
using Microsoft.Win32;
using PingMeter.Config;
using PingMeter.Ping;
using PingMeter.Taskbar;

namespace PingMeter.Widget;

/// <summary>
/// The borderless window that lives inside the taskbar: sparkline + color-coded ms readout.
/// One instance per taskbar; all instances render the same shared ping data.
/// </summary>
internal sealed class WidgetForm : Form
{
    // Colorkey for the layered window. Never pure black (0x000000) — a black colorkey
    // breaks dark-mode context menus on the Win11 taskbar.
    private static readonly Color KeyColor = Color.FromArgb(1, 0, 1);

    private sealed record Palette(Color Good, Color Warn, Color Bad, Color Muted, Color Background);

    private static readonly Palette DarkTaskbar = new(
        Color.FromArgb(102, 187, 106), Color.FromArgb(255, 179, 0), Color.FromArgb(239, 83, 80),
        Color.FromArgb(160, 160, 160), Color.FromArgb(32, 32, 32));

    // Darker shades of the same colors: the bright ones are 1.5 to 3:1 on a light taskbar,
    // these are above 5:1.
    private static readonly Palette LightTaskbar = new(
        Color.FromArgb(24, 112, 34), Color.FromArgb(140, 80, 0), Color.FromArgb(196, 26, 26),
        Color.FromArgb(96, 96, 96), Color.FromArgb(238, 238, 238));

    private const int SparklinePoints = 24;

    private readonly AppConfig _config;
    private readonly ToolTip _toolTip = new();
    private readonly System.Windows.Forms.Timer _hoverTimer = new() { Interval = 250 };
    private DateTime _hoverSince;
    private bool _tooltipShown;
    private StatsSnapshot? _snapshot;
    private bool _paused;
    private bool _lossVisible;
    private uint _dpi = 96;
    private Font _font;
    private Font _lossFont;
    private string _tooltipText = "PingMeter";

    /// <summary>Set when size-affecting config changed; the embedder repositions on next tick.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool LayoutDirty { get; set; }

    public event Action? SettingsRequested;

    public WidgetForm(AppConfig config, ContextMenuStrip menu)
    {
        _config = config;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None; // DPI handled manually from the taskbar's DPI
        DoubleBuffered = true;
        BackColor = KeyColor;
        ContextMenuStrip = menu;
        _font = CreateFont();
        _lossFont = CreateLossFont();
        DoubleClick += (_, _) => SettingsRequested?.Invoke();
        _hoverTimer.Tick += (_, _) => HoverTick();
        _hoverTimer.Start();
    }

    /// <summary>
    /// Colorkey transparency makes Windows route mouse input through the see-through pixels,
    /// so MouseEnter/ToolTip never fire in transparent mode. Poll the cursor instead and show
    /// the tooltip manually after a short dwell — works identically in both display modes.
    /// </summary>
    private void HoverTick()
    {
        if (!IsHandleCreated || !Visible)
            return;
        bool inside = new Rectangle(PointToScreen(Point.Empty), ClientSize).Contains(Cursor.Position);
        if (!inside)
        {
            _hoverSince = default;
            if (_tooltipShown)
            {
                _tooltipShown = false;
                _toolTip.Hide(this);
            }
            return;
        }
        if (_hoverSince == default)
            _hoverSince = DateTime.UtcNow;
        if (!_tooltipShown && (DateTime.UtcNow - _hoverSince).TotalMilliseconds >= 400)
        {
            _tooltipShown = true;
            _toolTip.Show(_tooltipText, this, 0, -Dpi(64));
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // COLORREF is 0x00BBGGRR
        uint key = (uint)(KeyColor.R | (KeyColor.G << 8) | (KeyColor.B << 16));
        NativeMethods.SetLayeredWindowAttributes(Handle, key, 0, NativeMethods.LWA_COLORKEY);
    }

    public void UpdateDpi(uint dpi)
    {
        if (dpi == _dpi)
            return;
        _dpi = dpi;
        _font.Dispose();
        _lossFont.Dispose();
        _font = CreateFont();
        _lossFont = CreateLossFont();
        LayoutDirty = true;
        Invalidate();
    }

    public void RefreshConfig()
    {
        LayoutDirty = true;
        Invalidate();
    }

    public void UpdateSnapshot(StatsSnapshot snapshot, bool paused, string target, string? dnsSummary)
    {
        _snapshot = snapshot;
        _paused = paused;
        _tooltipText = BuildTooltip(snapshot, paused, target, dnsSummary);
        // Loss stacks under the reading, so showing or hiding it never changes the
        // widget's size — no repositioning needed, just a repaint.
        _lossVisible = _config.ShowLossOnWidget && !paused && snapshot.LossPercent > 0;
        Invalidate();
    }

    public Size ComputeSize(int visibleBarHeight)
    {
        int height = Math.Max(Dpi(16), visibleBarHeight - Dpi(10));
        // Reserve for 3 digits so the width doesn't jitter as the ping moves.
        int textWidth = TextRenderer.MeasureText("888 ms", _font).Width;
        int width = Dpi(4) + textWidth + Dpi(4);
        if (_config.ShowSparkline)
            width += Dpi(36) + Dpi(6);
        return new Size(width, height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        bool transparent = _config.TransparentBackground;
        Palette palette = IsLightTheme() ? LightTaskbar : DarkTaskbar;
        Color background = transparent ? KeyColor : palette.Background;
        using (var bg = new SolidBrush(background))
            g.FillRectangle(bg, ClientRectangle);

        var snapshot = _snapshot;
        string text;
        Color textColor;
        if (_paused)
        {
            text = "||";
            textColor = palette.Muted;
        }
        else if (snapshot?.Current is not { } current)
        {
            text = "--";
            textColor = palette.Muted;
        }
        else if (current.IsLost)
        {
            text = "T/O";
            textColor = palette.Bad;
        }
        else
        {
            text = $"{current.RoundtripMs} ms";
            textColor = ColorFor(current.RoundtripMs!.Value, palette);
        }

        // Grayscale AA blends toward the colorkey and fringes when transparent; use crisp
        // single-bit rendering there, normal grid-fit AA on a solid background.
        g.TextRenderingHint = transparent
            ? TextRenderingHint.SingleBitPerPixelGridFit
            : TextRenderingHint.AntiAliasGridFit;

        int pad = Dpi(4);
        int textLeft = pad;
        if (_config.ShowSparkline)
        {
            var sparkRect = new Rectangle(pad, Dpi(3), Dpi(36), ClientSize.Height - Dpi(6));
            if (!_paused)
                DrawSparkline(g, sparkRect, snapshot, palette);
            textLeft = sparkRect.Right + Dpi(6);
        }

        using var brush = new SolidBrush(textColor);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };

        float columnLeft = textLeft;
        float columnWidth = ClientSize.Width - textLeft - pad;

        // Loss sits on a second line under the reading — the way the taskbar clock stacks
        // its time and date — so the widget keeps one width whether or not pings are missing.
        if (_lossVisible && snapshot != null)
        {
            string lossText = $"{Math.Max(1, (int)Math.Round(snapshot.LossPercent))}%";
            int mainHeight = _font.Height;
            int lossHeight = _lossFont.Height;
            float top = Math.Max(0f, (ClientSize.Height - mainHeight - lossHeight) / 2f);
            g.DrawString(text, _font, brush,
                new RectangleF(columnLeft, top, columnWidth, mainHeight), format);
            using var lossBrush = new SolidBrush(palette.Bad);
            g.DrawString(lossText, _lossFont, lossBrush,
                new RectangleF(columnLeft, top + mainHeight, columnWidth, lossHeight), format);
        }
        else
        {
            g.DrawString(text, _font, brush,
                new RectangleF(columnLeft, 0, columnWidth, ClientSize.Height), format);
        }
    }

    private void DrawSparkline(Graphics g, Rectangle rect, StatsSnapshot? snapshot, Palette palette)
    {
        long?[] series = snapshot?.Series ?? [];
        if (series.Length == 0)
            return;

        // Scale to the window max with a 50 ms floor so a quiet LAN doesn't look noisy.
        long scaleMax = Math.Max(50, series.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(0).Max());
        float barWidth = (float)rect.Width / SparklinePoints;

        for (int i = 0; i < series.Length && i < SparklinePoints; i++)
        {
            long? value = series[^(i + 1)]; // newest sample at the right edge
            float right = rect.Right - i * barWidth;
            float height = value is null
                ? rect.Height
                : Math.Max(2f, rect.Height * Math.Min(1f, value.Value / (float)scaleMax));
            Color color = value is null ? palette.Bad : ColorFor(value.Value, palette);
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, right - barWidth + 0.5f, rect.Bottom - height, Math.Max(1f, barWidth - 1f), height);
        }
    }

    private Color ColorFor(long ms, Palette palette) =>
        ms < _config.GreenBelowMs ? palette.Good :
        ms < _config.YellowBelowMs ? palette.Warn : palette.Bad;

    private static string BuildTooltip(StatsSnapshot snapshot, bool paused, string target, string? dnsSummary)
    {
        string text;
        if (paused)
        {
            text = $"{target}: paused";
        }
        else if (snapshot.SampleCount == 0)
        {
            text = $"{target}: waiting for first reply…";
        }
        else
        {
            string current = snapshot.Current is { } c ? (c.IsLost ? "timeout" : $"{c.RoundtripMs} ms") : "--";
            text = $"{target}\ncur {current} · min {snapshot.MinMs} · avg {snapshot.AvgMs} · max {snapshot.MaxMs}\nloss {snapshot.LossPercent:0.#}% of last {snapshot.SampleCount} · {snapshot.TotalLost:n0} of {snapshot.TotalSent:n0} since reset ({snapshot.TotalLossPercent:0.#}%)";
        }
        if (dnsSummary != null)
            text += $"\n{dnsSummary}";
        return text;
    }

    private Font CreateFont() => new("Segoe UI", Dpi(13), FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>Smaller face for the stacked loss line, so both fit the taskbar's height.</summary>
    private Font CreateLossFont() => new("Segoe UI", Dpi(10), FontStyle.Regular, GraphicsUnit.Pixel);

    private int Dpi(int px) => (int)Math.Round(px * _dpi / 96.0);

    private static bool IsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v ? v != 0 : true;
        }
        catch
        {
            return true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hoverTimer.Dispose();
            _toolTip.Dispose();
            _font.Dispose();
            _lossFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
