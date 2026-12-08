namespace BdaSignalRadar.Models;

/// <summary>
/// Telemetry reading from an individual BDA topology control node (e.g., Node #0 RF Tuner vs Node #1 Demodulator).
/// </summary>
public sealed class NodeSignalReading
{
    public required string FilterLabel { get; init; }
    public required int NodeId { get; init; }
    public int RawStrength { get; init; }
    public double NormalizedStrengthPercent { get; init; }
    public int QualityPercent { get; init; }
    public bool SignalPresent { get; init; }
    public bool SignalLocked { get; init; }
    public int StrengthHResult { get; init; }
    public int QualityHResult { get; init; }
    public int PresentHResult { get; init; }
    public int LockedHResult { get; init; }

    public string NodeTag => NodeId >= 0 ? $"Nó #{NodeId}" : $"{FilterLabel}(Direto)";

    public string FormatCompact()
    {
        string strPart = StrengthHResult >= 0
            ? $"{NormalizedStrengthPercent:F0}%({RawStrength})"
            : $"ERR(0x{StrengthHResult:X8})";
        string qualPart = QualityHResult >= 0
            ? $"{QualityPercent}%"
            : $"ERR(0x{QualityHResult:X8})";
        string presPart = PresentHResult >= 0
            ? (SignalPresent ? "1" : "0")
            : "ERR";
        string lockPart = LockedHResult >= 0
            ? (SignalLocked ? "1" : "0")
            : "ERR";

        return $"{NodeTag}[Força={strPart}, Qual={qualPart}, Pres={presPart}, Lock={lockPart}]";
    }
}

/// <summary>
/// Single telemetry snapshot polled from IBDA_SignalStatistics every 200 ms.
/// </summary>
public sealed class SignalTelemetry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public int FrequencyKHz { get; init; }
    public int? ChannelNumber { get; init; }

    /// <summary>
    /// Raw value returned by IBDA_SignalStatistics.get_SignalStrength (driver-specific:
    /// often dBm * 1000, dBm, 0..100, or 0..65535).
    /// </summary>
    public int RawStrength { get; init; }

    /// <summary>
    /// Normalized 0..100 strength representation for plotting alongside Quality %.
    /// </summary>
    public double NormalizedStrengthPercent { get; init; }

    /// <summary>
    /// Quality percentage (0..100) returned by IBDA_SignalStatistics.get_SignalQuality.
    /// </summary>
    public int QualityPercent { get; init; }

    public bool SignalPresent { get; init; }
    public bool SignalLocked { get; init; }

    public int StrengthHResult { get; init; }
    public int QualityHResult { get; init; }
    public int PresentHResult { get; init; }
    public int LockedHResult { get; init; }

    /// <summary>
    /// Individual readings from each discovered IBDA_SignalStatistics control node (e.g., Nó #0 and Nó #1).
    /// </summary>
    public IReadOnlyList<NodeSignalReading> NodeReadings { get; init; } = [];

    public string FormatNodesSummary() =>
        NodeReadings.Count == 0
            ? "(sem nós IBDA_SignalStatistics)"
            : string.Join(" | ", NodeReadings.Select(n => n.FormatCompact()));

    /// <summary>
    /// Converts typical BDA driver SignalStrength scales into a 0..100 plotting value while
    /// keeping the original raw integer visible in telemetry cards and logs.
    /// </summary>
    public static double NormalizeStrength(int rawStrength)
    {
        // Case 1: Driver reports 0..100 directly (very common on USB BDA drivers)
        if (rawStrength >= 0 && rawStrength <= 100)
            return rawStrength;

        // Case 2: Driver reports negative dBm (e.g. -95 to -20 dBm)
        if (rawStrength < 0 && rawStrength >= -120)
            return Math.Clamp((rawStrength + 100.0) / 80.0 * 100.0, 0.0, 100.0);

        // Case 3: Driver reports negative centi-dBm / milli-dBm (e.g. -95000 to -20000 or -9500 to -2000)
        if (rawStrength < -120 && rawStrength >= -12000)
        {
            double dbm = rawStrength / 100.0;
            return Math.Clamp((dbm + 100.0) / 80.0 * 100.0, 0.0, 100.0);
        }

        if (rawStrength < -12000 && rawStrength >= -120000)
        {
            double dbm = rawStrength / 1000.0;
            return Math.Clamp((dbm + 100.0) / 80.0 * 100.0, 0.0, 100.0);
        }

        // Case 4: Driver reports 0..65535 (16-bit unsigned scale)
        if (rawStrength > 100 && rawStrength <= 65535)
            return Math.Clamp(rawStrength / 655.35, 0.0, 100.0);

        // Fallback: clamp positive or very negative outliers
        return rawStrength > 0 ? 100.0 : 0.0;
    }

    public static string FormatRawStrength(int rawStrength)
    {
        if (rawStrength >= 0 && rawStrength <= 100)
            return $"{rawStrength}% (raw {rawStrength})";
        if (rawStrength < 0 && rawStrength >= -120)
            return $"{rawStrength} dBm";
        if (rawStrength < -120 && rawStrength >= -12000)
            return $"{rawStrength / 100.0:F1} dBm (raw {rawStrength})";
        if (rawStrength < -12000 && rawStrength >= -120000)
            return $"{rawStrength / 1000.0:F1} dBm (raw {rawStrength})";
        return $"raw {rawStrength}";
    }
}
