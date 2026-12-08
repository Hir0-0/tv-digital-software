using System.Drawing.Drawing2D;

namespace BdaSignalRadar.UI;

/// <summary>
/// Real-time double-buffered audio waveform oscilloscope + dual L/R Stereo VU Meter
/// driven by the DirectShow PCM 16-bit SampleGrabber callback.
/// </summary>
public sealed class AudioOscilloscopeControl : Control
{
    private readonly float[] _waveform = new float[512];
    private float _rmsL;
    private float _rmsR;
    private float _peakL;
    private float _peakR;
    private float _holdPeakL;
    private float _holdPeakR;

    public string StreamInfoText { get; set; } = "Aguardando áudio PCM...";

    public AudioOscilloscopeControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        BackColor = DarkTheme.BgConsole;
        MinimumSize = new Size(320, 150);
    }

    public void UpdateAudio(float[] waveformSnapshot, float rmsL, float rmsR, float peakL, float peakR, string streamInfo)
    {
        int len = Math.Min(waveformSnapshot.Length, _waveform.Length);
        Array.Copy(waveformSnapshot, _waveform, len);

        _rmsL = Math.Clamp(rmsL, 0f, 1f);
        _rmsR = Math.Clamp(rmsR, 0f, 1f);
        _peakL = Math.Clamp(peakL, 0f, 1f);
        _peakR = Math.Clamp(peakR, 0f, 1f);

        _holdPeakL = _peakL >= _holdPeakL ? _peakL : Math.Max(0f, _holdPeakL - 0.025f);
        _holdPeakR = _peakR >= _holdPeakR ? _peakR : Math.Max(0f, _holdPeakR - 0.025f);

        StreamInfoText = streamInfo;
        Invalidate();
    }

    public void Clear()
    {
        Array.Clear(_waveform);
        _rmsL = _rmsR = _peakL = _peakR = _holdPeakL = _holdPeakR = 0f;
        StreamInfoText = "Rádio FM desligado";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using (var bg = new SolidBrush(DarkTheme.BgConsole))
            g.FillRectangle(bg, ClientRectangle);

        using (var border = new Pen(DarkTheme.BorderSubtle))
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        int vuWidth = 76;
        int pad = 12;
        int topHeader = 28;

        Rectangle scopeRect = new(
            pad,
            topHeader,
            Math.Max(80, Width - pad * 3 - vuWidth),
            Math.Max(60, Height - topHeader - pad));

        Rectangle vuRect = new(
            scopeRect.Right + pad,
            topHeader,
            vuWidth,
            scopeRect.Height);

        // Header line
        using (var hdrFont = new Font("Consolas", 8.5f, FontStyle.Bold))
        using (var hdrBrush = new SolidBrush(DarkTheme.TextSecondary))
        {
            g.DrawString($"OSCILOSCÓPIO ÁUDIO FM  ·  {StreamInfoText}", hdrFont, hdrBrush, pad, 7);
            g.DrawString("VU L/R", hdrFont, hdrBrush, vuRect.Left + 12, 7);
        }

        DrawOscilloscope(g, scopeRect);
        DrawStereoVu(g, vuRect);
    }

    private void DrawOscilloscope(Graphics g, Rectangle rect)
    {
        using (var fill = new SolidBrush(Color.FromArgb(14, 19, 27)))
            g.FillRectangle(fill, rect);

        // Grid lines
        using (var gridPen = new Pen(Color.FromArgb(28, 38, 52), 1f) { DashStyle = DashStyle.Dot })
        {
            float midY = rect.Top + rect.Height / 2f;
            g.DrawLine(gridPen, rect.Left, rect.Top + rect.Height * 0.25f, rect.Right, rect.Top + rect.Height * 0.25f);
            g.DrawLine(gridPen, rect.Left, rect.Top + rect.Height * 0.75f, rect.Right, rect.Top + rect.Height * 0.75f);

            for (int i = 1; i < 8; i++)
            {
                float x = rect.Left + rect.Width * (i / 8f);
                g.DrawLine(gridPen, x, rect.Top, x, rect.Bottom);
            }

            using var centerPen = new Pen(Color.FromArgb(46, 62, 82), 1f);
            g.DrawLine(centerPen, rect.Left, midY, rect.Right, midY);
        }

        // Waveform polyline
        float centerY = rect.Top + rect.Height / 2f;
        float ampY = rect.Height * 0.44f;
        PointF[] pts = new PointF[_waveform.Length];
        for (int i = 0; i < _waveform.Length; i++)
        {
            float x = rect.Left + (i / (float)(_waveform.Length - 1)) * rect.Width;
            float y = centerY - Math.Clamp(_waveform[i], -1f, 1f) * ampY;
            pts[i] = new PointF(x, y);
        }

        using (var glowPen = new Pen(Color.FromArgb(60, DarkTheme.AccentCyan), 4.5f))
            g.DrawLines(glowPen, pts);

        using (var wavePen = new Pen(DarkTheme.AccentCyan, 1.8f))
            g.DrawLines(wavePen, pts);

        using (var border = new Pen(DarkTheme.BorderStrong))
            g.DrawRectangle(border, rect);
    }

    private void DrawStereoVu(Graphics g, Rectangle rect)
    {
        using (var fill = new SolidBrush(Color.FromArgb(14, 19, 27)))
            g.FillRectangle(fill, rect);

        int barW = (rect.Width - 22) / 2;
        int barH = Math.Max(20, rect.Height - 24);
        Rectangle barL = new(rect.Left + 8, rect.Top + 6, barW, barH);
        Rectangle barR = new(barL.Right + 6, rect.Top + 6, barW, barH);

        DrawVuBar(g, barL, _rmsL, _holdPeakL, "L");
        DrawVuBar(g, barR, _rmsR, _holdPeakR, "R");

        using (var border = new Pen(DarkTheme.BorderStrong))
            g.DrawRectangle(border, rect);
    }

    private static void DrawVuBar(Graphics g, Rectangle bar, float level, float peakHold, string label)
    {
        // Convert linear level into perceptual 0..1 meter deflection
        float norm = Math.Clamp((float)Math.Pow(level * 1.6f, 0.65), 0f, 1f);
        float peakNorm = Math.Clamp((float)Math.Pow(peakHold * 1.4f, 0.65), 0f, 1f);

        const int segments = 18;
        float segH = (bar.Height - (segments - 1) * 2f) / segments;

        for (int s = 0; s < segments; s++)
        {
            float frac = (s + 1) / (float)segments;
            float y = bar.Bottom - (s + 1) * segH - s * 2f;

            Color activeColor = frac > 0.85f
                ? DarkTheme.AccentRed
                : frac > 0.65f
                    ? DarkTheme.AccentAmber
                    : DarkTheme.AccentEmerald;

            Color color = frac <= norm ? activeColor : Color.FromArgb(26, 34, 46);
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, bar.Left, y, bar.Width, Math.Max(2f, segH));
        }

        if (peakNorm > 0.02f)
        {
            float py = bar.Bottom - peakNorm * bar.Height;
            using var pen = new Pen(Color.White, 2f);
            g.DrawLine(pen, bar.Left, py, bar.Right, py);
        }

        using var font = new Font("Consolas", 8f, FontStyle.Bold);
        using var lblBrush = new SolidBrush(DarkTheme.TextSecondary);
        g.DrawString(label, font, lblBrush, bar.Left + bar.Width / 2f - 4, bar.Bottom + 3);
    }
}
