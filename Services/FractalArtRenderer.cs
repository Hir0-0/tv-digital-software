using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BdaSignalRadar.Services;

public enum FractalAlgorithm
{
    ChaoticJulia = 0,
    PerturbedBurningShip = 1,
    GenerativeRfSpirals = 2,
    FlowFieldNebula = 3
}

public enum FractalColorPalette
{
    DerivedFromSeed = 0,
    RfJitterPalette = 1,
    NeonCyber = 2,
    ThermalSpectrum = 3
}

public sealed class FractalParameters
{
    public byte[] SeedBytes { get; set; } = new byte[32];
    public string SeedHex { get; set; } = string.Empty;
    public ulong SeedUInt64 { get; set; }
    public double JitterMicros { get; set; }
    public double PeakJitterMicros { get; set; }
    public double RawShannonEntropy { get; set; }

    public FractalAlgorithm Algorithm { get; set; } = FractalAlgorithm.ChaoticJulia;
    public FractalColorPalette ColorPalette { get; set; } = FractalColorPalette.DerivedFromSeed;

    public int MaxIterations { get; set; } = 220;
    public double ChaosFactor { get; set; } = 0.50;   // 0.0 .. 1.0
    public double Zoom { get; set; } = 1.0;           // 0.25 .. 1000+
    public double Distortion { get; set; } = 0.25;    // 0.0 .. 1.0
    public double CenterX { get; set; }
    public double CenterY { get; set; }

    // Derived deterministic complex constant C (real, imag) for Julia / HUD readout
    public double ConstantCReal { get; set; } = -0.742;
    public double ConstantCImag { get; set; } = 0.184;

    // Continuous Live Jitter modulation state (smooth Lerp / EMA offsets)
    public double OrbitOffsetX { get; set; }
    public double OrbitOffsetY { get; set; }
    public double ColorPhase { get; set; }
    public double BreathOffset { get; set; }

    public Color[] Swatches { get; set; } = new Color[5];

    public FractalParameters Clone() => new()
    {
        SeedBytes = (byte[])SeedBytes.Clone(),
        SeedHex = SeedHex,
        SeedUInt64 = SeedUInt64,
        JitterMicros = JitterMicros,
        PeakJitterMicros = PeakJitterMicros,
        RawShannonEntropy = RawShannonEntropy,
        Algorithm = Algorithm,
        ColorPalette = ColorPalette,
        MaxIterations = MaxIterations,
        ChaosFactor = ChaosFactor,
        Zoom = Zoom,
        Distortion = Distortion,
        CenterX = CenterX,
        CenterY = CenterY,
        ConstantCReal = ConstantCReal,
        ConstantCImag = ConstantCImag,
        OrbitOffsetX = OrbitOffsetX,
        OrbitOffsetY = OrbitOffsetY,
        ColorPhase = ColorPhase,
        BreathOffset = BreathOffset,
        Swatches = (Color[])Swatches.Clone()
    };

    public static string GetAlgorithmDisplayName(FractalAlgorithm alg) => alg switch
    {
        FractalAlgorithm.ChaoticJulia => "Fractal Julia Caótico (Complexo)",
        FractalAlgorithm.PerturbedBurningShip => "Burning Ship / Mandelbrot Perturbado",
        FractalAlgorithm.GenerativeRfSpirals => "Geometria Generativa & Espirais RF",
        FractalAlgorithm.FlowFieldNebula => "Campo de Fluxo / Nebulosa Procedural",
        _ => alg.ToString()
    };

    public static string GetPaletteDisplayName(FractalColorPalette pal) => pal switch
    {
        FractalColorPalette.DerivedFromSeed => "Derivada da Seed (Automática)",
        FractalColorPalette.RfJitterPalette => "Paleta Jitter RF (Ciano, Magenta, Violeta, Ouro)",
        FractalColorPalette.NeonCyber => "Neon Cyber",
        FractalColorPalette.ThermalSpectrum => "Espectro Térmico",
        _ => pal.ToString()
    };
}

public sealed class FractalRenderResult
{
    public required Bitmap Bitmap { get; init; }
    public required long ElapsedMs { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
}

/// <summary>
/// Deterministic seed-to-art parameter mapper and multi-threaded native LockBits renderer
/// supporting 4 procedural/fractal algorithms and 4 color mappings with zero external libraries.
/// </summary>
public static class FractalArtRenderer
{
    /// <summary>
    /// Deterministically initializes sliders, complex constant C, zoom center, and 5-color swatches
    /// from a 256-bit SHA-256 hardware jitter seed.
    /// </summary>
    public static FractalParameters DeriveFromSeed(
        byte[] seedBytes,
        FractalAlgorithm algorithm,
        FractalColorPalette palette,
        double jitterMicros,
        double peakJitterMicros,
        double rawEntropy)
    {
        byte[] safeSeed = Ensure32Bytes(seedBytes);
        double u0 = ReadUnitDouble(safeSeed, 0);
        double u1 = ReadUnitDouble(safeSeed, 4);
        double u2 = ReadUnitDouble(safeSeed, 8);
        double u3 = ReadUnitDouble(safeSeed, 12);
        double u4 = ReadUnitDouble(safeSeed, 16);

        var p = new FractalParameters
        {
            SeedBytes = safeSeed,
            SeedHex = Convert.ToHexString(safeSeed),
            SeedUInt64 = BinaryPrimitives.ReadUInt64BigEndian(safeSeed),
            JitterMicros = jitterMicros,
            PeakJitterMicros = peakJitterMicros,
            RawShannonEntropy = rawEntropy,
            Algorithm = algorithm,
            ColorPalette = palette,
            MaxIterations = 140 + (int)(u2 * 240.0), // 140 .. 380 default range
            ChaosFactor = Math.Round(0.20 + u3 * 0.65, 3),
            Distortion = Math.Round(0.10 + u4 * 0.55, 3),
            Zoom = 1.0,
            CenterX = 0.0,
            CenterY = 0.0
        };

        // Pick a guaranteed rich Julia constant C near the Mandelbrot cardioid/bulb boundary
        ComputeConstantC(p, u0, u1);

        // Algorithm-specific rich initial framing
        if (algorithm == FractalAlgorithm.PerturbedBurningShip)
        {
            // Interesting Burning Ship / Mandelbrot boundary anchor regions
            (double cx, double cy, double z)[] anchors =
            [
                (-1.755, -0.035, 3.8),  // Burning Ship mini-armada
                (-0.45, -0.58, 1.35),   // Main hull filaments
                (-1.62, -0.02, 2.2),    // Mast & bow
                (-0.745, 0.125, 2.4)    // Seahorse perturbation region
            ];
            var anchor = anchors[safeSeed[20] % anchors.Length];
            p.CenterX = anchor.cx + (u0 - 0.5) * 0.08;
            p.CenterY = anchor.cy + (u1 - 0.5) * 0.08;
            p.Zoom = anchor.z;
        }
        else if (algorithm == FractalAlgorithm.ChaoticJulia)
        {
            p.CenterX = 0.0;
            p.CenterY = 0.0;
            p.Zoom = 0.95 + u0 * 0.35;
        }
        else if (algorithm == FractalAlgorithm.GenerativeRfSpirals)
        {
            p.CenterX = 0.0;
            p.CenterY = 0.0;
            p.Zoom = 1.0;
        }
        else
        {
            p.CenterX = (u0 - 0.5) * 2.0;
            p.CenterY = (u1 - 0.5) * 2.0;
            p.Zoom = 1.15 + u1 * 0.6;
        }

        p.Swatches = ResolveSwatches(safeSeed, palette);
        return p;
    }

    public static void RecomputeConstantCForChaos(FractalParameters p)
    {
        byte[] safeSeed = Ensure32Bytes(p.SeedBytes);
        double u0 = ReadUnitDouble(safeSeed, 0);
        double u1 = ReadUnitDouble(safeSeed, 4);
        ComputeConstantC(p, u0, u1);
    }

    public static Color[] ResolveSwatches(byte[] seedBytes, FractalColorPalette palette)
    {
        return palette switch
        {
            FractalColorPalette.RfJitterPalette =>
            [
                Color.FromArgb(7, 11, 22),
                Color.FromArgb(109, 40, 217),  // Violeta
                Color.FromArgb(0, 212, 255),   // Ciano
                Color.FromArgb(225, 29, 143),  // Magenta
                Color.FromArgb(255, 209, 102)  // Ouro
            ],
            FractalColorPalette.NeonCyber =>
            [
                Color.FromArgb(5, 8, 16),
                Color.FromArgb(18, 58, 128),
                Color.FromArgb(0, 245, 212),
                Color.FromArgb(155, 93, 229),
                Color.FromArgb(241, 91, 181)
            ],
            FractalColorPalette.ThermalSpectrum =>
            [
                Color.FromArgb(8, 4, 16),
                Color.FromArgb(88, 28, 135),
                Color.FromArgb(220, 38, 38),
                Color.FromArgb(249, 115, 22),
                Color.FromArgb(254, 240, 138)
            ],
            _ => DeriveSeedPalette(Ensure32Bytes(seedBytes))
        };
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static FractalRenderResult Render(
        FractalParameters parameters,
        int width,
        int height,
        CancellationToken ct,
        bool fastPreview = false)
    {
        width = Math.Max(64, width);
        height = Math.Max(64, height);

        var sw = Stopwatch.StartNew();
        Color[] swatches = parameters.Swatches is { Length: 5 }
            ? parameters.Swatches
            : ResolveSwatches(parameters.SeedBytes, parameters.ColorPalette);

        (byte[] lutB, byte[] lutG, byte[] lutR) = BuildColorLut(swatches);

        var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);

        try
        {
            int stride = data.Stride;
            byte[] pixels = new byte[stride * height];

            switch (parameters.Algorithm)
            {
                case FractalAlgorithm.ChaoticJulia:
                    RenderChaoticJulia(parameters, width, height, stride, pixels, lutB, lutG, lutR, fastPreview, ct);
                    break;
                case FractalAlgorithm.PerturbedBurningShip:
                    RenderPerturbedBurningShip(parameters, width, height, stride, pixels, lutB, lutG, lutR, fastPreview, ct);
                    break;
                case FractalAlgorithm.GenerativeRfSpirals:
                    RenderGenerativeRfSpirals(parameters, width, height, stride, pixels, lutB, lutG, lutR, fastPreview, ct);
                    break;
                case FractalAlgorithm.FlowFieldNebula:
                    RenderFlowFieldNebula(parameters, width, height, stride, pixels, lutB, lutG, lutR, fastPreview, ct);
                    break;
            }

            ct.ThrowIfCancellationRequested();
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        catch
        {
            bmp.UnlockBits(data);
            bmp.Dispose();
            throw;
        }

        bmp.UnlockBits(data);
        sw.Stop();

        return new FractalRenderResult
        {
            Bitmap = bmp,
            ElapsedMs = sw.ElapsedMilliseconds,
            Width = width,
            Height = height
        };
    }

    /// <summary>
    /// Draws a crisp, resolution-scaled Dark Mode HUD bar directly onto an exported PNG bitmap.
    /// </summary>
    public static void DrawHudFooter(Bitmap bitmap, string hudText)
    {
        if (bitmap == null || string.IsNullOrWhiteSpace(hudText)) return;

        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        float scaleFactor = Math.Clamp(bitmap.Width / 1080f, 0.85f, 2.2f);
        int hudH = Math.Clamp((int)Math.Round(32f * scaleFactor), 26, 68);
        float fontSize = Math.Clamp(9.0f * scaleFactor, 8.2f, 18.0f);

        Rectangle hudRect = new(0, bitmap.Height - hudH, bitmap.Width, hudH);
        using var bg = new SolidBrush(Color.FromArgb(208, 10, 14, 20));
        using var topLine = new Pen(Color.FromArgb(140, 45, 212, 191), Math.Max(1f, scaleFactor));
        using var font = new Font("Consolas", fontSize, FontStyle.Regular);
        using var brush = new SolidBrush(Color.FromArgb(235, 240, 246));

        g.FillRectangle(bg, hudRect);
        g.DrawLine(topLine, 0, hudRect.Top, bitmap.Width, hudRect.Top);

        int padX = (int)Math.Round(12f * scaleFactor);
        RectangleF textRect = new(padX, hudRect.Top, Math.Max(40, bitmap.Width - padX * 2), hudH);
        using var fmt = new StringFormat
        {
            LineAlignment = StringAlignment.Center,
            Alignment = StringAlignment.Near,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString(hudText, font, brush, textRect, fmt);
    }

    /// <summary>
    /// Smooth triangle-wave color cycling: identity when phase == 0, continuous and seam-free as phase advances.
    /// </summary>
    private static double ApplyColorPhase(double t, double phase)
    {
        if (Math.Abs(phase) < 1e-9) return Math.Clamp(t, 0.0, 1.0);
        double u = (t + phase) % 2.0;
        if (u < 0.0) u += 2.0;
        return u <= 1.0 ? u : 2.0 - u;
    }

    // =========================================================================
    // ALGORITHM 1: CHAOTIC JULIA FRACTAL (COMPLEX)
    // =========================================================================

    private static void RenderChaoticJulia(
        FractalParameters p,
        int width,
        int height,
        int stride,
        byte[] pixels,
        byte[] lutB,
        byte[] lutG,
        byte[] lutR,
        bool fastPreview,
        CancellationToken ct)
    {
        double cRe = p.ConstantCReal;
        double cIm = p.ConstantCImag;
        int maxIter = Math.Clamp(p.MaxIterations, 50, 600);
        if (fastPreview) maxIter = Math.Min(maxIter, 240);

        double scale = 3.0 / (Math.Max(0.1, p.Zoom) * Math.Min(width, height));
        double cx = p.CenterX;
        double cy = p.CenterY;
        double dist = Math.Clamp(p.Distortion + p.BreathOffset * 0.35, 0.0, 1.25);
        double phase = (p.SeedBytes[24] / 255.0) * Math.PI * 2.0 + p.BreathOffset * 1.8;
        double colorPhase = p.ColorPhase;

        var opts = new ParallelOptions { CancellationToken = ct };
        Parallel.For(0, height, opts, y =>
        {
            int rowOff = y * stride;
            double y0 = (y - height * 0.5) * scale + cy;

            for (int x = 0; x < width; x++)
            {
                double x0 = (x - width * 0.5) * scale + cx;
                double zr = x0;
                double zi = y0;

                if (dist > 0.005)
                {
                    double warp = dist * 0.14;
                    zr += warp * Math.Sin(y0 * 3.2 + phase);
                    zi += warp * Math.Cos(x0 * 3.2 - phase);
                }

                int iter = 0;
                double zr2 = zr * zr;
                double zi2 = zi * zi;

                while (zr2 + zi2 <= 16.0 && iter < maxIter)
                {
                    zi = 2.0 * zr * zi + cIm;
                    zr = zr2 - zi2 + cRe;
                    zr2 = zr * zr;
                    zi2 = zi * zi;
                    iter++;
                }

                int off = rowOff + x * 3;
                if (iter >= maxIter)
                {
                    // Interior subtle glow using final orbit trap distance
                    double trap = Math.Clamp(Math.Sqrt(zr2 + zi2) * 0.35, 0.0, 1.0);
                    int idx = (int)(trap * 65.0);
                    pixels[off] = (byte)(lutB[idx] * 0.55);
                    pixels[off + 1] = (byte)(lutG[idx] * 0.55);
                    pixels[off + 2] = (byte)(lutR[idx] * 0.55);
                }
                else
                {
                    double logZn = Math.Log(zr2 + zi2) * 0.5;
                    double nu = iter + 1.0 - Math.Log(Math.Max(1e-9, logZn / Math.Log(2.0))) / Math.Log(2.0);
                    double rawT = Math.Abs(Math.Sin(nu * 0.095 + 0.15)) * 0.85 + Math.Clamp(nu / maxIter, 0.0, 1.0) * 0.15;
                    double t = ApplyColorPhase(rawT, colorPhase);
                    int idx = Math.Clamp((int)(t * 511.0), 0, 511);
                    pixels[off] = lutB[idx];
                    pixels[off + 1] = lutG[idx];
                    pixels[off + 2] = lutR[idx];
                }
            }
        });
    }

    // =========================================================================
    // ALGORITHM 2: BURNING SHIP / PERTURBED MANDELBROT
    // =========================================================================

    private static void RenderPerturbedBurningShip(
        FractalParameters p,
        int width,
        int height,
        int stride,
        byte[] pixels,
        byte[] lutB,
        byte[] lutG,
        byte[] lutR,
        bool fastPreview,
        CancellationToken ct)
    {
        int maxIter = Math.Clamp(p.MaxIterations, 50, 600);
        if (fastPreview) maxIter = Math.Min(maxIter, 220);

        double scale = 3.2 / (Math.Max(0.1, p.Zoom) * Math.Min(width, height));
        double cx = p.CenterX;
        double cy = p.CenterY;

        // Seed + Chaos + live jitter breath control exponent & Burning Ship vs Mandelbrot perturbation
        double uExp = ReadUnitDouble(p.SeedBytes, 10);
        double exponent = 1.85 + uExp * 0.65 + (p.ChaosFactor - 0.5) * 0.85 + p.BreathOffset * 0.14;
        bool useGeneralPower = Math.Abs(exponent - 2.0) > 0.03;
        bool burningShipMode = (p.SeedBytes[21] & 1) == 0 || p.Distortion >= 0.30;
        double effDist = Math.Clamp(p.Distortion + p.BreathOffset * 0.25, 0.0, 1.25);
        double perturbRe = (p.ChaosFactor - 0.5) * 0.18 * effDist + p.OrbitOffsetX * 1.45;
        double perturbIm = ((p.SeedBytes[22] / 255.0) - 0.5) * 0.18 * effDist + p.OrbitOffsetY * 1.45;
        double colorPhase = p.ColorPhase;

        var opts = new ParallelOptions { CancellationToken = ct };
        Parallel.For(0, height, opts, y =>
        {
            int rowOff = y * stride;
            double cIm = (y - height * 0.5) * scale + cy;

            for (int x = 0; x < width; x++)
            {
                double cRe = (x - width * 0.5) * scale + cx;
                double zr = perturbRe;
                double zi = perturbIm;

                int iter = 0;
                double r2 = zr * zr + zi * zi;

                if (!useGeneralPower)
                {
                    while (r2 <= 16.0 && iter < maxIter)
                    {
                        double ar = burningShipMode ? Math.Abs(zr) : zr;
                        double ai = burningShipMode ? Math.Abs(zi) : zi;
                        double nextR = ar * ar - ai * ai + cRe;
                        double nextI = 2.0 * ar * ai + cIm;
                        zr = nextR;
                        zi = nextI;
                        r2 = zr * zr + zi * zi;
                        iter++;
                    }
                }
                else
                {
                    while (r2 <= 16.0 && iter < maxIter)
                    {
                        double ar = burningShipMode ? Math.Abs(zr) : zr;
                        double ai = burningShipMode ? Math.Abs(zi) : zi;
                        double mag = Math.Sqrt(ar * ar + ai * ai);
                        double theta = Math.Atan2(ai, ar) * exponent;
                        double powMag = Math.Pow(mag, exponent);
                        zr = powMag * Math.Cos(theta) + cRe;
                        zi = powMag * Math.Sin(theta) + cIm;
                        r2 = zr * zr + zi * zi;
                        iter++;
                    }
                }

                int off = rowOff + x * 3;
                if (iter >= maxIter)
                {
                    pixels[off] = lutB[0];
                    pixels[off + 1] = lutG[0];
                    pixels[off + 2] = lutR[0];
                }
                else
                {
                    double smooth = iter + 1.0 - Math.Log(Math.Max(1e-9, Math.Log(Math.Sqrt(r2)))) / Math.Log(Math.Max(1.5, exponent));
                    double rawT = Math.Clamp(Math.Pow(smooth / maxIter, 0.58) * 1.45, 0.0, 1.0);
                    double t = ApplyColorPhase(rawT, colorPhase);
                    int idx = Math.Clamp((int)(t * 511.0), 0, 511);
                    pixels[off] = lutB[idx];
                    pixels[off + 1] = lutG[idx];
                    pixels[off + 2] = lutR[idx];
                }
            }
        });
    }

    // =========================================================================
    // ALGORITHM 3: GENERATIVE GEOMETRY & RF SPIRALS (CLIFFORD ATTRACTOR + HARMONICS)
    // =========================================================================

    private static void RenderGenerativeRfSpirals(
        FractalParameters p,
        int width,
        int height,
        int stride,
        byte[] pixels,
        byte[] lutB,
        byte[] lutG,
        byte[] lutR,
        bool fastPreview,
        CancellationToken ct)
    {
        // Derive Clifford attractor parameters (a, b, c, d) from seed + chaos + smooth live jitter orbit
        double a = -1.9 + ReadUnitDouble(p.SeedBytes, 0) * 3.8;
        double b = -1.9 + ReadUnitDouble(p.SeedBytes, 4) * 3.8;
        double c = -1.6 + ReadUnitDouble(p.SeedBytes, 8) * 3.2;
        double d = -1.6 + ReadUnitDouble(p.SeedBytes, 12) * 3.2;

        // Avoid degenerate near-zero attractors
        if (Math.Abs(a) < 1.15) a = a >= 0 ? 1.45 : -1.45;
        if (Math.Abs(b) < 1.15) b = b >= 0 ? 1.55 : -1.55;
        a += (p.ChaosFactor - 0.5) * 0.65 + p.OrbitOffsetX * 2.2;
        b -= (p.ChaosFactor - 0.5) * 0.55 - p.OrbitOffsetY * 2.2;
        c += p.BreathOffset * 0.25;
        d -= p.BreathOffset * 0.20;

        double spiralFreq = 2.0 + (p.SeedBytes[16] % 7);
        double spiralHarmonic = 3.0 + (p.SeedBytes[17] % 9);
        double dist = Math.Clamp(p.Distortion + p.BreathOffset * 0.30, 0.0, 1.0);
        double spiralPhase = p.ColorPhase * Math.PI * 2.0;
        double colorPhase = p.ColorPhase;

        int totalPoints = fastPreview
            ? Math.Clamp(p.MaxIterations * 1100, 110_000, 260_000)
            : Math.Clamp(p.MaxIterations * 2600, 180_000, 1_500_000);
        int threads = Math.Max(1, Environment.ProcessorCount);
        int pointsPerThread = totalPoints / threads;

        int pixelCount = width * height;
        int[] density = new int[pixelCount];
        float[] colorAcc = new float[pixelCount];

        double halfW = width * 0.5;
        double halfH = height * 0.5;
        double scale = Math.Min(width, height) * 0.215 * Math.Max(0.1, p.Zoom);
        double cx = p.CenterX;
        double cy = p.CenterY;

        var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = threads };
        Parallel.For(0, threads, opts, tid =>
        {
            double x = ((p.SeedBytes[tid % 32] / 255.0) - 0.5) * 0.5;
            double y = ((p.SeedBytes[(tid + 7) % 32] / 255.0) - 0.5) * 0.5;

            // Warm-up iterations to settle onto the attractor manifold
            for (int w = 0; w < 60; w++)
            {
                double nx = Math.Sin(a * y) + c * Math.Cos(a * x);
                double ny = Math.Sin(b * x) + d * Math.Cos(b * y);
                x = nx;
                y = ny;
            }

            // Local histogram avoids lock contention across threads
            int[] localDensity = new int[pixelCount];
            float[] localCol = new float[pixelCount];

            for (int i = 0; i < pointsPerThread; i++)
            {
                double nx = Math.Sin(a * y) + c * Math.Cos(a * x);
                double ny = Math.Sin(b * x) + d * Math.Cos(b * y);

                double px = nx;
                double py = ny;

                // Blend parametric RF harmonic spiral modulation controlled by Distortion + Live Breath
                if (dist > 0.02 && (i & 3) == 0)
                {
                    double theta = i * 0.0045 + tid * 0.7 + spiralPhase * 0.35;
                    double r = 1.6 * (0.45 + 0.55 * Math.Sin(theta * spiralFreq * 0.15 + p.BreathOffset * 2.0));
                    double sx = r * Math.Cos(theta) + 0.42 * Math.Sin(theta * spiralHarmonic);
                    double sy = r * Math.Sin(theta) + 0.42 * Math.Cos(theta * spiralFreq);
                    px = nx * (1.0 - dist * 0.65) + sx * (dist * 0.65);
                    py = ny * (1.0 - dist * 0.65) + sy * (dist * 0.65);
                }

                int ix = (int)((px - cx) * scale + halfW);
                int iy = (int)((py - cy) * scale + halfH);

                if ((uint)ix < (uint)width && (uint)iy < (uint)height)
                {
                    int idx = iy * width + ix;
                    localDensity[idx]++;
                    double velocity = Math.Sqrt((nx - x) * (nx - x) + (ny - y) * (ny - y));
                    localCol[idx] += (float)Math.Clamp(velocity * 0.38, 0.05, 1.0);
                }

                x = nx;
                y = ny;
            }

            lock (density)
            {
                for (int k = 0; k < pixelCount; k++)
                {
                    if (localDensity[k] > 0)
                    {
                        density[k] += localDensity[k];
                        colorAcc[k] += localCol[k];
                    }
                }
            }
        });

        int maxDensity = 1;
        for (int i = 0; i < pixelCount; i++)
            if (density[i] > maxDensity) maxDensity = density[i];

        double invLogMax = 1.0 / Math.Log(1.0 + maxDensity);

        Parallel.For(0, height, opts, y =>
        {
            int rowOff = y * stride;
            int rowIdx = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = rowIdx + x;
                int hits = density[idx];
                int off = rowOff + x * 3;

                if (hits == 0)
                {
                    pixels[off] = lutB[0];
                    pixels[off + 1] = lutG[0];
                    pixels[off + 2] = lutR[0];
                }
                else
                {
                    double lum = Math.Pow(Math.Log(1.0 + hits) * invLogMax, 0.72);
                    double hueMix = Math.Clamp(colorAcc[idx] / hits, 0.0, 1.0);
                    double rawT = lum * 0.68 + hueMix * 0.32;
                    double t = ApplyColorPhase(rawT, colorPhase);
                    int lutIdx = Math.Clamp((int)(t * 511.0), 1, 511);

                    double gain = 0.25 + 0.75 * lum;
                    pixels[off] = (byte)Math.Clamp(lutB[lutIdx] * gain, 0, 255);
                    pixels[off + 1] = (byte)Math.Clamp(lutG[lutIdx] * gain, 0, 255);
                    pixels[off + 2] = (byte)Math.Clamp(lutR[lutIdx] * gain, 0, 255);
                }
            }
        });
    }

    // =========================================================================
    // ALGORITHM 4: PROCEDURAL FLOW FIELD / DOMAIN-WARPED FBM NEBULA
    // =========================================================================

    private static void RenderFlowFieldNebula(
        FractalParameters p,
        int width,
        int height,
        int stride,
        byte[] pixels,
        byte[] lutB,
        byte[] lutG,
        byte[] lutR,
        bool fastPreview,
        CancellationToken ct)
    {
        uint seedHash = BinaryPrimitives.ReadUInt32LittleEndian(p.SeedBytes.AsSpan(0, 4));
        int octaves = Math.Clamp(3 + p.MaxIterations / 95, 3, fastPreview ? 4 : 7);
        double warpStrength = 0.8 + p.ChaosFactor * 2.4 + p.BreathOffset * 0.55;
        double jitterMod = 1.0 + (p.JitterMicros % 100.0) * 0.004 + Math.Clamp(p.Distortion + p.BreathOffset * 0.35, 0.0, 1.35) * 1.4;
        double shiftX = ReadUnitDouble(p.SeedBytes, 8) * 7.5 + p.OrbitOffsetX * 4.5 + p.BreathOffset * 0.75;
        double shiftY = ReadUnitDouble(p.SeedBytes, 12) * 7.5 + p.OrbitOffsetY * 4.5 - p.BreathOffset * 0.60;
        double colorPhase = p.ColorPhase;

        double scale = 3.4 / (Math.Max(0.1, p.Zoom) * Math.Min(width, height));
        double cx = p.CenterX;
        double cy = p.CenterY;

        var opts = new ParallelOptions { CancellationToken = ct };
        Parallel.For(0, height, opts, y =>
        {
            int rowOff = y * stride;
            double py = (y - height * 0.5) * scale + cy;

            for (int x = 0; x < width; x++)
            {
                double px = (x - width * 0.5) * scale + cx;

                double qx = Fbm(px + shiftX, py + shiftY, octaves, seedHash);
                double qy = Fbm(px + 5.2 - shiftY, py + 1.3 + shiftX, octaves, seedHash ^ 0x9E3779B9u);

                double rx = Fbm(px + warpStrength * qx + 1.7, py + warpStrength * qy + 9.2, octaves, seedHash ^ 0x85EBCA6Bu);
                double ry = Fbm(px + warpStrength * qx + 8.3, py + warpStrength * qy + 2.8, octaves, seedHash ^ 0xC2B2AE35u);

                double f = Fbm(px + warpStrength * jitterMod * rx, py + warpStrength * jitterMod * ry, octaves, seedHash);
                double ridge = 1.0 - Math.Abs(2.0 * f - 1.0);
                double combined = Math.Clamp(f * 0.62 + ridge * ridge * 0.38, 0.0, 1.0);
                double t = ApplyColorPhase(combined, colorPhase);

                int idx = Math.Clamp((int)(t * 511.0), 0, 511);
                int off = rowOff + x * 3;
                pixels[off] = lutB[idx];
                pixels[off + 1] = lutG[idx];
                pixels[off + 2] = lutR[idx];
            }
        });
    }

    private static double Fbm(double x, double y, int octaves, uint seed)
    {
        double value = 0.0;
        double amp = 0.5;
        double freq = 1.0;

        for (int i = 0; i < octaves; i++)
        {
            value += amp * ValueNoise2D(x * freq, y * freq, seed + (uint)(i * 1013904223));
            // Subtle rotation between octaves removes axis-aligned grid artifacts
            double nx = x * 0.8 - y * 0.6;
            double ny = x * 0.6 + y * 0.8;
            x = nx;
            y = ny;
            freq *= 2.02;
            amp *= 0.5;
        }

        return value;
    }

    private static double ValueNoise2D(double x, double y, uint seed)
    {
        int ix = (int)Math.Floor(x);
        int iy = (int)Math.Floor(y);
        double fx = x - ix;
        double fy = y - iy;

        double ux = fx * fx * (3.0 - 2.0 * fx);
        double uy = fy * fy * (3.0 - 2.0 * fy);

        double a = Hash2D(ix, iy, seed);
        double b = Hash2D(ix + 1, iy, seed);
        double c = Hash2D(ix, iy + 1, seed);
        double d = Hash2D(ix + 1, iy + 1, seed);

        return a + (b - a) * ux + (c - a) * uy + (a - b - c + d) * ux * uy;
    }

    private static double Hash2D(int x, int y, uint seed)
    {
        uint h = (uint)x * 374761393u + (uint)y * 668265263u + seed * 1442695041u;
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0x00FFFFFFu) / 16777215.0;
    }

    // =========================================================================
    // SEED-TO-PARAMETER & COLOR PALETTE HELPERS
    // =========================================================================

    private static void ComputeConstantC(FractalParameters p, double u0, double u1)
    {
        // Curated rich boundary neighborhoods around the Mandelbrot set so every seed creates vivid Julia spirals
        (double Re, double Im)[] seeds =
        [
            (-0.745, 0.186),  // Double spiral seahorse
            (-0.800, 0.156),  // Electric dragon
            (-0.400, 0.600),  // Rabbit swirl
            (0.285, 0.010),   // San Marco galaxy
            (-0.70176, -0.3842), // Snowflake web
            (-0.835, -0.2321), // Deep filament
            (-0.123, 0.745),  // Douady rabbit
            (0.355, 0.355)    // Golden vortex
        ];

        var baseC = seeds[p.SeedBytes[2] % seeds.Length];
        double chaosSpread = 0.045 + p.ChaosFactor * 0.11;
        p.ConstantCReal = Math.Round(baseC.Re + (u0 - 0.5) * chaosSpread, 5);
        p.ConstantCImag = Math.Round(baseC.Im + (u1 - 0.5) * chaosSpread, 5);
    }

    private static Color[] DeriveSeedPalette(byte[] seed)
    {
        double baseHue = (seed[0] / 255.0) * 360.0;
        double hueStep = 42.0 + (seed[1] / 255.0) * 78.0; // Analogous-to-triadic vibrant harmony
        double satBoost = 0.72 + (seed[3] / 255.0) * 0.24;

        Color c0 = HslToRgb(baseHue, 0.45, 0.05);                                  // Deep dark background
        Color c1 = HslToRgb((baseHue + hueStep * 0.7) % 360.0, satBoost, 0.26);    // Rich shadow tone
        Color c2 = HslToRgb((baseHue + hueStep * 1.5) % 360.0, satBoost, 0.50);    // Primary vivid midtone
        Color c3 = HslToRgb((baseHue + hueStep * 2.4) % 360.0, Math.Min(1.0, satBoost + 0.08), 0.62); // Secondary accent
        Color c4 = HslToRgb((baseHue + hueStep * 3.1) % 360.0, 0.85, 0.86);        // Luminous highlight
        return [c0, c1, c2, c3, c4];
    }

    private static (byte[] B, byte[] G, byte[] R) BuildColorLut(Color[] stops)
    {
        byte[] b = new byte[512];
        byte[] g = new byte[512];
        byte[] r = new byte[512];

        int segments = stops.Length - 1;
        for (int i = 0; i < 512; i++)
        {
            double pos = (i / 511.0) * segments;
            int idx = Math.Min(segments - 1, (int)pos);
            double frac = pos - idx;

            Color cA = stops[idx];
            Color cB = stops[idx + 1];

            r[i] = (byte)Math.Round(cA.R + (cB.R - cA.R) * frac);
            g[i] = (byte)Math.Round(cA.G + (cB.G - cA.G) * frac);
            b[i] = (byte)Math.Round(cA.B + (cB.B - cA.B) * frac);
        }

        return (b, g, r);
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = l - c * 0.5;

        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromArgb(
            Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255));
    }

    private static byte[] Ensure32Bytes(byte[]? input)
    {
        byte[] result = new byte[32];
        if (input != null && input.Length > 0)
            Buffer.BlockCopy(input, 0, result, 0, Math.Min(32, input.Length));
        return result;
    }

    private static double ReadUnitDouble(byte[] seed, int offset)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(seed.AsSpan(offset % (seed.Length - 3), 4));
        return v / (double)uint.MaxValue;
    }
}
