namespace BdaSignalRadar.Models;

/// <summary>
/// Selects which Network Provider / Tuning Space strategy to use when initializing the BDA graph.
/// Legacy ISDB-T USB drivers (such as ZT-UB10) sometimes expose themselves as DVB-T 6 MHz tuners
/// rather than native Windows 7+ ISDB-T tuners.
/// </summary>
public enum NetworkProviderMode
{
    IsdbT6MHz = 0,
    DvbTGeneric6MHz = 1
}

public sealed record NetworkProviderOption(NetworkProviderMode Mode, string DisplayName, string TechnicalDetail)
{
    public static IReadOnlyList<NetworkProviderOption> All { get; } =
    [
        new(
            NetworkProviderMode.IsdbT6MHz,
            "ISDB-T (6 MHz)",
            "Microsoft Network Provider + ISDB-T TuningSpace (SystemType=ISDBTerrestrial, BW=6MHz)"),
        new(
            NetworkProviderMode.DvbTGeneric6MHz,
            "DVB-T Genérico (6 MHz)",
            "Microsoft DVBT Network Provider + DVB-T TuningSpace (SystemType=Terrestrial, BW=6MHz)")
    ];

    public override string ToString() => DisplayName;
}
