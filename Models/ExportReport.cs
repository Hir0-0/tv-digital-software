namespace BdaSignalRadar.Models;

public sealed class ExportReport
{
    public string Application { get; init; } = "BDA Signal Radar";
    public DateTime ExportedAt { get; init; } = DateTime.Now;
    public string SelectedDevice { get; init; } = string.Empty;
    public string NetworkProviderMode { get; init; } = string.Empty;
    public int? LastFrequencyKHz { get; init; }
    public int PeakQualityPercent { get; init; }
    public int PeakRawStrength { get; init; }
    public IReadOnlyList<ScanChannelResult> ScanResults { get; init; } = [];
    public IReadOnlyList<DiagnosticLogEntry> DiagnosticLogs { get; init; } = [];
}
