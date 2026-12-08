using System.Drawing.Drawing2D;
using BdaSignalRadar.Models;

namespace BdaSignalRadar.UI;

/// <summary>
/// Double-buffered real-time oscilloscope chart plotting Signal Quality (%) and Signal Strength
/// over a rolling 30-second window (150 samples at 200 ms polling) with Peak Hold guide lines.
/// </summary>
public sealed class SignalChartControl : Control
{
    private const double WindowSeconds = 30.0;
    private readonly List<SignalTelemetry> _samples = new(200);

    public double PeakQualityPercent { get; set; }
    public double PeakStrengthNormalized { get; set; }
    public string HeaderContextText { get; set; } = "Aguardando conexão do tuner...";

    public SignalChartControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        BackColor = DarkTheme.BgConsole;
        ForeColor = DarkTheme.TextPrimary;
        MinimumSize = new Size(320, 180);
    }

    public void AddSample(SignalTelemetry sample)
    {
        _samples.Add(sample);
        DateTime cutoff = sample.Timestamp.AddSeconds(-(WindowSeconds + 1.0));
        while (_samples.Count > 0 && _samples[0].Timestamp < cutoff)
        {
            _samples.RemoveAt(0);
        }

        Invalidate();
    }

    public void ClearSamples()
    {
        _samples.Clear();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Rectangle bounds = ClientRectangle;
        using (var bgBrush = new SolidBrush(DarkTheme.BgConsole))
            g.FillRectangle(bgBrush, bounds);

        // Outer border
        using (var borderPen = new Pen(DarkTheme.BorderSubtle, 1f))
            g.DrawRectangle(borderPen, 0, 0, bounds.Width - 1, bounds.Height - 1);

        int padLeft = 48;
        int padRight = 18;
        int padTop = 38;
        int padBottom = 28;

        Rectangle plot = new(
            padLeft,
            padTop,
            Math.Max(40, bounds.Width - padLeft - padRight),
            Math.Max(40, bounds.Height - padTop - padBottom));

        // Plot surface fill
        using (var plotBg = new SolidBrush(Color.FromArgb(16, 21, 29)))
            g.FillRectangle(plotBg, plot);

        DrawGrid(g, plot);
        DrawHeaderAndLegend(g, bounds);

        if (_samples.Count > 0)
        {
            DateTime now = _samples[^1].Timestamp;
            DrawPeakLines(g, plot);
            DrawSeries(g, plot, now, s => s.NormalizedStrengthPercent, DarkTheme.AccentCyan, fillArea: false);
            DrawSeries(g, plot, now, s => s.QualityPercent, DarkTheme.AccentEmerald, fillArea: true);
        }
        else
        {
            DrawEmptyPrompt(g, plot);
        }

        // Plot border on top
        using (var plotBorder = new Pen(DarkTheme.BorderStrong, 1f))
            g.DrawRectangle(plotBorder, plot);
    }

    private static void DrawGrid(Graphics g, Rectangle plot)
    {
        using var gridPen = new Pen(Color.FromArgb(30, 40, 54), 1f) { DashStyle = DashStyle.Dot };
        using var axisBrush = new SolidBrush(DarkTheme.TextMuted);
        using var labelFont = new Font("Consolas", 8f);

        // Horizontal percentage grid lines (0, 25, 50, 75, 100%)
        for (int pct = 0; pct <= 100; pct += 25)
        {
            float y = plot.Bottom - (pct / 100f) * plot.Height;
            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);

            string lbl = $"{pct,3}%";
            SizeF sz = g.MeasureString(lbl, labelFont);
            g.DrawString(lbl, labelFont, axisBrush, plot.Left - sz.Width - 6, y - sz.Height / 2f);
        }

        // Vertical time grid lines (-30s .. 0s every 5 seconds)
        for (int sec = 0; sec <= 30; sec += 5)
        {
            float ratio = sec / (float)WindowSeconds;
            float x = plot.Left + ratio * plot.Width;
            g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);

            int relSec = sec - 30;
            string lbl = relSec == 0 ? "0s" : $"{relSec}s";
            SizeF sz = g.MeasureString(lbl, labelFont);
            g.DrawString(lbl, labelFont, axisBrush, x - sz.Width / 2f, plot.Bottom + 5);
        }
    }

    private void DrawHeaderAndLegend(Graphics g, Rectangle bounds)
    {
        using var titleFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        using var legendFont = new Font("Consolas", 8.5f, FontStyle.Regular);
        using var titleBrush = new SolidBrush(DarkTheme.TextSecondary);

        g.DrawString(HeaderContextText, titleFont, titleBrush, 12, 10);

        // Right-aligned legend
        int right = bounds.Width - 16;
        string qualText = _samples.Count > 0
            ? $"Qualidade: {_samples[^1].QualityPercent}% (Pico {PeakQualityPercent:F0}%)"
            : "Qualidade (%)";
        string strText = _samples.Count > 0
            ? $"Força: {_samples[^1].NormalizedStrengthPercent:F0}% (Pico {PeakStrengthNormalized:F0}%)"
            : "Força (norm.)";

        SizeF qSize = g.MeasureString(qualText, legendFont);
        SizeF sSize = g.MeasureString(strText, legendFont);

        float qX = right - qSize.Width;
        using (var qBrush = new SolidBrush(DarkTheme.AccentEmerald))
        {
            g.FillEllipse(qBrush, qX - 13, 14, 8, 8);
            g.DrawString(qualText, legendFont, qBrush, qX, 11);
        }

        float sX = qX - 28 - sSize.Width;
        using (var sBrush = new SolidBrush(DarkTheme.AccentCyan))
        {
            g.FillEllipse(sBrush, sX - 13, 14, 8, 8);
            g.DrawString(strText, legendFont, sBrush, sX, 11);
        }
    }

    private void DrawPeakLines(Graphics g, Rectangle plot)
    {
        if (PeakQualityPercent > 0)
        {
            float yq = plot.Bottom - (float)(Math.Clamp(PeakQualityPercent, 0, 100) / 100.0) * plot.Height;
            using var pen = new Pen(Color.FromArgb(130, DarkTheme.AccentEmerald), 1f) { DashStyle = DashStyle.Dash };
            g.DrawLine(pen, plot.Left, yq, plot.Right, yq);
        }

        if (PeakStrengthNormalized > 0)
        {
            float ys = plot.Bottom - (float)(Math.Clamp(PeakStrengthNormalized, 0, 100) / 100.0) * plot.Height;
            using var pen = new Pen(Color.FromArgb(110, DarkTheme.AccentCyan), 1f) { DashStyle = DashStyle.Dash };
            g.DrawLine(pen, plot.Left, ys, plot.Right, ys);
        }
    }

    private void DrawSeries(
        Graphics g,
        Rectangle plot,
        DateTime now,
        Func<SignalTelemetry, double> selector,
        Color color,
        bool fillArea)
    {
        var points = new List<PointF>(_samples.Count);
        foreach (var s in _samples)
        {
            double ageSec = (now - s.Timestamp).TotalSeconds;
            if (ageSec > WindowSeconds + 0.5) continue;

            float x = plot.Right - (float)(Math.Clamp(ageSec, 0, WindowSeconds) / WindowSeconds) * plot.Width;
            double val = Math.Clamp(selector(s), 0.0, 100.0);
            float y = plot.Bottom - (float)(val / 100.0) * plot.Height;
            points.Add(new PointF(x, y));
        }

        if (points.Count == 0) return;

        if (fillArea && points.Count >= 2)
        {
            using var path = new GraphicsPath();
            path.AddLine(points[0].X, plot.Bottom, points[0].X, points[0].Y);
            path.AddLines(points.ToArray());
            path.AddLine(points[^1].X, points[^1].Y, points[^1].X, plot.Bottom);
            path.CloseFigure();

            using var grad = new LinearGradientBrush(
                plot,
                Color.FromArgb(55, color),
                Color.FromArgb(4, color),
                LinearGradientMode.Vertical);
            g.FillPath(grad, path);
        }

        if (points.Count >= 2)
        {
            using var pen = new Pen(color, 2.2f)
            {
                LineJoin = LineJoin.Round,
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLines(pen, points.ToArray());
        }

        // Live endpoint dot
        PointF last = points[^1];
        using var glowBrush = new SolidBrush(Color.FromArgb(80, color));
        using var dotBrush = new SolidBrush(color);
        g.FillEllipse(glowBrush, last.X - 6, last.Y - 6, 12, 12);
        g.FillEllipse(dotBrush, last.X - 3.5f, last.Y - 3.5f, 7, 7);
    }

    private static void DrawEmptyPrompt(Graphics g, Rectangle plot)
    {
        string msg = "Conecte o tuner BDA para iniciar a telemetria em tempo real (janela de 30s · polling 200 ms)";
        using var font = new Font("Segoe UI", 9.5f);
        using var brush = new SolidBrush(DarkTheme.TextMuted);
        SizeF sz = g.MeasureString(msg, font);
        g.DrawString(msg, font, brush,
            plot.Left + (plot.Width - sz.Width) / 2f,
            plot.Top + (plot.Height - sz.Height) / 2f);
    }
}
