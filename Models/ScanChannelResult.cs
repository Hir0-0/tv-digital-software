namespace BdaSignalRadar.Models;

/// <summary>
/// Aggregated measurement for a single UHF channel during Quick Scan.
/// </summary>
public sealed class ScanChannelResult
{
    public int Channel { get; init; }
    public int FrequencyKHz { get; init; }
    public int PeakQualityPercent { get; init; }
    public int PeakRawStrength { get; init; }
    public double PeakStrengthNormalized { get; init; }
    public bool AnySignalPresent { get; init; }
    public bool AnySignalLocked { get; init; }
    public int SamplesCollected { get; init; }
    public int TuneHResult { get; init; }
    public DateTime ScannedAt { get; init; } = DateTime.Now;

    public bool IsDetected => PeakQualityPercent > 0 || AnySignalLocked;

    public string StatusText =>
        AnySignalLocked ? "LOCKED" :
        PeakQualityPercent > 0 ? "SINAL DETECTADO" :
        AnySignalPresent ? "PORTADORA" :
        "SEM SINAL";
}
