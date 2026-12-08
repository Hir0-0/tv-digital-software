namespace BdaSignalRadar.Models;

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

        // Case 3: Driver reports negative micro-dBm / milli-dBm (e.g. -95000 to -20000 or -9500 to -2000)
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
