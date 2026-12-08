namespace BdaSignalRadar.Models;

/// <summary>
/// Represents a BDA Network Tuner device discovered under KSCATEGORY_BDA_NETWORK_TUNER.
/// </summary>
public sealed class BdaDeviceInfo
{
    public required int Index { get; init; }
    public required string Name { get; init; }
    public required string DevicePath { get; init; }
    public bool IsPreferredTarget => Name.Contains("ZT-UB10", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => IsPreferredTarget ? $"{Name}  ★" : Name;
}
