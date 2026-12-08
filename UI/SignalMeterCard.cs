using System.Drawing.Drawing2D;

namespace BdaSignalRadar.UI;

/// <summary>
/// Compact technical telemetry card displaying either a live metered value with Peak Hold
/// or a boolean LED status indicator (SignalPresent / SignalLocked).
/// </summary>
public sealed class SignalMeterCard : Control
{
    public string Title { get; set; } = string.Empty;
    public string MainValueText { get; set; } = "--";
    public string SubValueText { get; set; } = string.Empty;
    public string PeakText { get; set; } = string.Empty;
    public Color AccentColor { get; set; } = DarkTheme.AccentCyan;
    public double BarPercent { get; set; }
    public double PeakBarPercent { get; set; }
    public bool IsLedMode { get; set; }
    public bool LedActive { get; set; }

    public SignalMeterCard()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        BackColor = DarkTheme.BgSurface;
        MinimumSize = new Size(160, 86);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Rectangle r = new(0, 0, Width - 1, Height - 1);
        using (var bg = new SolidBrush(DarkTheme.BgSurface))
            g.FillRectangle(bg, r);

        Color borderColor = IsLedMode && LedActive ? AccentColor : DarkTheme.BorderSubtle;
        using (var border = new Pen(borderColor, 1f))
            g.DrawRectangle(border, r);

        // Top accent hairline
        Color topBarColor = IsLedMode ? (LedActive ? AccentColor : DarkTheme.BorderSubtle) : AccentColor;
        using (var topBrush = new SolidBrush(topBarColor))
            g.FillRectangle(topBrush, 1, 1, Width - 2, 2);

        // Title
        using var titleFont = new Font("Segoe UI", 8f, FontStyle.Bold);
        using var titleBrush = new SolidBrush(DarkTheme.TextSecondary);
        g.DrawString(Title.ToUpperInvariant(), titleFont, titleBrush, 12, 9);

        // Peak badge top-right
        if (!string.IsNullOrEmpty(PeakText))
        {
            using var peakFont = new Font("Consolas", 8f, FontStyle.Bold);
            using var peakBrush = new SolidBrush(DarkTheme.AccentAmber);
            SizeF psz = g.MeasureString(PeakText, peakFont);
            g.DrawString(PeakText, peakFont, peakBrush, Width - psz.Width - 10, 9);
        }

        if (IsLedMode)
        {
            Color ledColor = LedActive ? AccentColor : Color.FromArgb(65, 76, 94);
            int ledY = 34;
            if (LedActive)
            {
                using var glow = new SolidBrush(Color.FromArgb(65, AccentColor));
                g.FillEllipse(glow, 10, ledY - 3, 22, 22);
            }
            using (var ledBrush = new SolidBrush(ledColor))
                g.FillEllipse(ledBrush, 14, ledY + 1, 14, 14);

            using var valFont = new Font("Consolas", 13.5f, FontStyle.Bold);
            using var valBrush = new SolidBrush(LedActive ? AccentColor : DarkTheme.TextMuted);
            g.DrawString(MainValueText, valFont, valBrush, 36, 30);

            if (!string.IsNullOrEmpty(SubValueText))
            {
                using var subFont = new Font("Consolas", 8f);
                using var subBrush = new SolidBrush(DarkTheme.TextMuted);
                g.DrawString(SubValueText, subFont, subBrush, 12, Height - 20);
            }
        }
        else
        {
            using var valFont = new Font("Consolas", 16f, FontStyle.Bold);
            using var valBrush = new SolidBrush(DarkTheme.TextPrimary);
            g.DrawString(MainValueText, valFont, valBrush, 11, 25);

            if (!string.IsNullOrEmpty(SubValueText))
            {
                using var subFont = new Font("Consolas", 8f);
                using var subBrush = new SolidBrush(DarkTheme.TextSecondary);
                SizeF ssz = g.MeasureString(SubValueText, subFont);
                g.DrawString(SubValueText, subFont, subBrush, Width - ssz.Width - 10, 34);
            }

            // Segmented-style progress track
            Rectangle track = new(12, Height - 20, Math.Max(20, Width - 24), 9);
            using (var trackBg = new SolidBrush(DarkTheme.BgConsole))
                g.FillRectangle(trackBg, track);

            int fillW = (int)Math.Round(track.Width * Math.Clamp(BarPercent, 0, 100) / 100.0);
            if (fillW > 0)
            {
                using var fillBrush = new SolidBrush(AccentColor);
                g.FillRectangle(fillBrush, track.X, track.Y, fillW, track.Height);
            }

            // Peak hold tick on the bar
            if (PeakBarPercent > 0)
            {
                int peakX = track.X + (int)Math.Round(track.Width * Math.Clamp(PeakBarPercent, 0, 100) / 100.0);
                peakX = Math.Clamp(peakX, track.Left + 1, track.Right - 1);
                using var peakPen = new Pen(DarkTheme.AccentAmber, 2f);
                g.DrawLine(peakPen, peakX, track.Top - 2, peakX, track.Bottom + 2);
            }

            using (var trackBorder = new Pen(DarkTheme.BorderSubtle, 1f))
                g.DrawRectangle(trackBorder, track);
        }
    }
}
