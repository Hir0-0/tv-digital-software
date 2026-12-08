using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BdaSignalRadar.UI;

/// <summary>
/// Real-time 64x64 pixel noise bitmap visualizer displaying whitened RF hardware entropy bytes.
/// </summary>
public sealed class EntropyCanvasControl : Control
{
    private const int GridSize = 64;
    private readonly Bitmap _bitmap = new(GridSize, GridSize, PixelFormat.Format24bppRgb);

    public string Caption { get; set; } = "CANVAS DE ENTROPIA 64×64 (PÓS-SHA-256)";

    public EntropyCanvasControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        BackColor = DarkTheme.BgConsole;
        MinimumSize = new Size(210, 230);
    }

    public void UpdatePixels(byte[] bytes4096)
    {
        if (bytes4096 == null || bytes4096.Length < GridSize * GridSize)
            return;

        var rect = new Rectangle(0, 0, GridSize, GridSize);
        BitmapData data = _bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            byte[] rgb = new byte[stride * GridSize];

            for (int y = 0; y < GridSize; y++)
            {
                int rowOff = y * stride;
                int srcRow = y * GridSize;
                for (int x = 0; x < GridSize; x++)
                {
                    byte v = bytes4096[srcRow + x];
                    // Crisp technical cyan-emerald monochrome luminance mapping (BGR order in 24bppRgb)
                    rgb[rowOff + x * 3 + 0] = v;                         // B
                    rgb[rowOff + x * 3 + 1] = (byte)Math.Min(255, v + 12); // G
                    rgb[rowOff + x * 3 + 2] = (byte)(v * 0.45);          // R
                }
            }

            Marshal.Copy(rgb, 0, data.Scan0, rgb.Length);
        }
        finally
        {
            _bitmap.UnlockBits(data);
        }

        Invalidate();
    }

    public void Clear()
    {
        UpdatePixels(new byte[GridSize * GridSize]);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        using (var bg = new SolidBrush(DarkTheme.BgConsole))
            g.FillRectangle(bg, ClientRectangle);

        using (var border = new Pen(DarkTheme.BorderSubtle))
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        using (var font = new Font("Consolas", 8f, FontStyle.Bold))
        using (var brush = new SolidBrush(DarkTheme.TextSecondary))
            g.DrawString(Caption, font, brush, 8, 6);

        int topPad = 24;
        int pad = 10;
        int side = Math.Max(64, Math.Min(Width - pad * 2, Height - topPad - pad));
        int left = (Width - side) / 2;
        int top = topPad + Math.Max(0, (Height - topPad - pad - side) / 2);

        Rectangle target = new(left, top, side, side);

        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(_bitmap, target);

        using var frame = new Pen(DarkTheme.BorderStrong, 1f);
        g.DrawRectangle(frame, target);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _bitmap.Dispose();
        base.Dispose(disposing);
    }
}
