using System.Drawing.Drawing2D;
using BdaSignalRadar.Services;

namespace BdaSignalRadar.UI;

/// <summary>
/// Interactive double-buffered canvas for async fractal/procedural art rendering
/// with mouse-wheel zoom, drag-to-pan, double-click reset, and a discreet telemetry HUD footer.
/// </summary>
public sealed class FractalCanvasControl : Control
{
    private Bitmap? _bitmap;
    private bool _isDragging;
    private Point _dragStartPoint;
    private Point _dragDelta;
    private bool _isRendering;
    private string? _statusBadgeText;
    private Color _statusBadgeColor = DarkTheme.AccentCyan;
    private string _hudText = "Aguardando semente USB Jitter...";

    public event Action<double, double>? PanCompleted;
    public event Action<double, double, double>? ZoomRequested; // zoomFactor, normOffsetX (-0.5..0.5), normOffsetY (-0.5..0.5)
    public event Action? ViewResetRequested;

    public bool IsRendering
    {
        get => _isRendering;
        set
        {
            if (_isRendering != value)
            {
                _isRendering = value;
                Invalidate();
            }
        }
    }

    public void SetStatusBadge(string? text, Color? color = null)
    {
        string? normalized = string.IsNullOrWhiteSpace(text) ? null : text;
        Color targetColor = color ?? DarkTheme.AccentCyan;
        if (_statusBadgeText != normalized || _statusBadgeColor != targetColor)
        {
            _statusBadgeText = normalized;
            _statusBadgeColor = targetColor;
            Invalidate();
        }
    }

    public FractalCanvasControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        BackColor = DarkTheme.BgConsole;
        Cursor = Cursors.Hand;
        MinimumSize = new Size(340, 260);
    }

    public void SetRenderedImage(Bitmap newBitmap, string hudText)
    {
        Bitmap? old = _bitmap;
        _bitmap = newBitmap;
        _hudText = hudText;
        _dragDelta = Point.Empty;
        old?.Dispose();
        Invalidate();
    }

    public Bitmap? CloneCurrentBitmap()
    {
        return _bitmap != null ? (Bitmap)_bitmap.Clone() : null;
    }

    public void UpdateHudText(string hudText)
    {
        _hudText = hudText;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _isDragging = true;
            _dragStartPoint = e.Location;
            _dragDelta = Point.Empty;
            Cursor = Cursors.SizeAll;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isDragging)
        {
            _dragDelta = new Point(e.X - _dragStartPoint.X, e.Y - _dragStartPoint.Y);
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isDragging && e.Button == MouseButtons.Left)
        {
            _isDragging = false;
            Cursor = Cursors.Hand;

            int dx = e.X - _dragStartPoint.X;
            int dy = e.Y - _dragStartPoint.Y;
            _dragDelta = Point.Empty;

            if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2)
            {
                PanCompleted?.Invoke(dx, dy);
            }
            else
            {
                Invalidate();
            }
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Width <= 0 || Height <= 0) return;

        double factor = e.Delta > 0 ? 1.35 : (1.0 / 1.35);
        double normX = (e.X - Width * 0.5) / Math.Min(Width, Height);
        double normY = (e.Y - Height * 0.5) / Math.Min(Width, Height);
        ZoomRequested?.Invoke(factor, normX, normY);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left)
            ViewResetRequested?.Invoke();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using (var bg = new SolidBrush(DarkTheme.BgConsole))
            g.FillRectangle(bg, ClientRectangle);

        if (_bitmap != null)
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            Rectangle dest = new(_dragDelta.X, _dragDelta.Y, Width, Height);
            g.DrawImage(_bitmap, dest);
        }
        else
        {
            string msg = "Clique em \"Iniciar / Gerar Nova Arte\" para renderizar a partir do Jitter USB (ZT-UB10)";
            using var font = new Font("Segoe UI", 10f);
            using var brush = new SolidBrush(DarkTheme.TextMuted);
            SizeF sz = g.MeasureString(msg, font);
            g.DrawString(msg, font, brush, (Width - sz.Width) / 2f, (Height - sz.Height) / 2f);
        }

        // Top-right status / live / rendering badge
        string? badgeText = _statusBadgeText ?? (_isRendering ? "⟳ Renderizando..." : null);
        if (!string.IsNullOrEmpty(badgeText))
        {
            Color badgeColor = _statusBadgeText != null ? _statusBadgeColor : DarkTheme.AccentCyan;
            using var bFont = new Font("Consolas", 8.4f, FontStyle.Bold);
            SizeF textSize = g.MeasureString(badgeText, bFont);
            int bw = (int)Math.Ceiling(textSize.Width) + 16;
            Rectangle badge = new(Math.Max(8, Width - bw - 12), 10, bw, 24);
            using var bBg = new SolidBrush(Color.FromArgb(205, 14, 20, 30));
            using var bBorder = new Pen(badgeColor, 1f);
            using var bBrush = new SolidBrush(badgeColor);
            g.FillRectangle(bBg, badge);
            g.DrawRectangle(bBorder, badge);
            g.DrawString(badgeText, bFont, bBrush, badge.X + 8, badge.Y + 5);
        }

        // Discreet HUD footer overlay
        int hudH = 28;
        Rectangle hudRect = new(1, Height - hudH - 1, Math.Max(10, Width - 2), hudH);
        using (var hudBg = new SolidBrush(Color.FromArgb(195, 10, 14, 20)))
            g.FillRectangle(hudBg, hudRect);
        using (var hudLine = new Pen(Color.FromArgb(90, DarkTheme.BorderStrong)))
            g.DrawLine(hudLine, hudRect.Left, hudRect.Top, hudRect.Right, hudRect.Top);

        using (var hudFont = new Font("Consolas", 8.2f, FontStyle.Regular))
        using (var hudBrush = new SolidBrush(DarkTheme.TextPrimary))
        {
            var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            RectangleF textRect = new(hudRect.X + 10, hudRect.Y + 7, Math.Max(40, hudRect.Width - 20), hudH - 8);
            g.DrawString(_hudText, hudFont, hudBrush, textRect, fmt);
        }

        using var outerBorder = new Pen(DarkTheme.BorderSubtle);
        g.DrawRectangle(outerBorder, 0, 0, Width - 1, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }
        base.Dispose(disposing);
    }
}
