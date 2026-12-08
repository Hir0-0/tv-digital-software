namespace BdaSignalRadar.Models;

/// <summary>
/// Represents a captured procedural fractal artwork frame stored in the session gallery
/// and embedded into the offline single-file HTML gallery export.
/// </summary>
public sealed class CapturedArtItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ImagePngBase64 { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.Now;

    public string SeedHex { get; set; } = string.Empty;
    public ulong SeedUInt64 { get; set; }
    public double JitterMicros { get; set; }
    public double PeakJitterMicros { get; set; }
    public double RawShannonEntropy { get; set; }

    public string Algorithm { get; set; } = string.Empty;
    public string AlgorithmId { get; set; } = string.Empty;
    public string ColorPalette { get; set; } = string.Empty;

    public double ConstantCReal { get; set; }
    public double ConstantCImag { get; set; }
    public int MaxIterations { get; set; }
    public double ChaosFactor { get; set; }
    public double Zoom { get; set; }
    public double Distortion { get; set; }
    public double ColorPhase { get; set; }
    public double CenterX { get; set; }
    public double CenterY { get; set; }

    public int Width { get; set; }
    public int Height { get; set; }
    public string[] PaletteHex { get; set; } = new string[5];
}
