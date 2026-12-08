namespace BdaSignalRadar.Bda;

/// <summary>
/// Verified Windows DirectShow / BDA CLSIDs, IIDs, and Network Type GUIDs for Windows 10/11 x64.
/// Supplements DirectShowLib.Standard with Windows 7+ ISDB-T and Generic Network Provider GUIDs.
/// </summary>
public static class BdaGuids
{
    /// <summary>
    /// Microsoft Generic Network Provider (Windows Vista/7/10/11).
    /// Required for ISDB-T tuning spaces and supported as fallback for DVB-T.
    /// </summary>
    public static readonly Guid ClsidNetworkProvider = new("B2F3A67C-29DA-4C78-8831-091ED509A475");

    /// <summary>
    /// Legacy Microsoft DVB-T Network Provider filter & DVB-T Network Type GUID.
    /// Widely required by older USB BDA drivers (e.g., 2008-era ISDB-T sticks exposing DVB-T BDA).
    /// </summary>
    public static readonly Guid ClsidDvbTNetworkProvider = new("216C62DF-6D7F-4E9A-8571-05F14EDB766A");

    /// <summary>
    /// Windows 7+ ISDB-T Network Type GUID (Default Tuning Spaces: Local ISDB-T Digital Antenna).
    /// </summary>
    public static readonly Guid IsdbTNetworkType = new("95037F6F-3AC7-4452-B6C4-45A9CE9292A2");
    public const string IsdbTNetworkTypeString = "{95037F6F-3AC7-4452-B6C4-45A9CE9292A2}";
    public const string DvbTNetworkTypeString = "{216C62DF-6D7F-4E9A-8571-05F14EDB766A}";

    /// <summary>
    /// Alternative ISDB / DVB / ATSC Network Type GUIDs for diagnostic identification in ITunerCap.
    /// </summary>
    public static readonly Guid IsdbSNetworkType = new("B0A4E6A0-6A1A-4B83-BB5B-903E1D90E6B6");
    public static readonly Guid DvbSNetworkType = new("FA4B375A-45B4-4D45-8440-263957B11623");
    public static readonly Guid DvbCNetworkType = new("DC0C0FE7-0485-4266-B93F-68FBF80ED834");
    public static readonly Guid AtscNetworkType = new("0DAD2FDD-5FD7-11D3-8F50-00C04F7971E2");

    /// <summary>
    /// Key BDA control node interface IIDs discovered via IBDA_Topology.
    /// </summary>
    public static readonly Guid IidBdaSignalStatistics = new("1347D106-CF3A-428A-A5CB-AC0D9A2A4338");
    public static readonly Guid IidBdaFrequencyFilter = new("71985F47-1CA1-11D3-9CC8-00C04F7971E0");
    public static readonly Guid IidBdaAutoDemodulate = new("DDF15B12-BD25-11D2-9CA0-00C04F7971E0");
    public static readonly Guid IidBdaDigitalDemodulator = new("EF30F379-985B-4D10-B640-A79D5E04E1E0");

    /// <summary>
    /// Standard PCM 16-bit audio MediaSubType (MEDIASUBTYPE_PCM) and Microsoft DTV-DVD Audio Decoder CLSID.
    /// </summary>
    public static readonly Guid MediaSubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid ClsidMsDtvDvdAudioDecoder = new("E1F1A0B8-BEEE-490D-BA7C-066C40B5E2B9");

    /// <summary>
    /// DVBSystemType.ISDBTerrestrial = 3 (added in Windows 7 SDK tuner.h, missing from legacy DirectShowLib enum).
    /// </summary>
    public const int DvbSystemTypeIsdbTerrestrial = 3;

    public static string DescribeNetworkType(Guid guid)
    {
        if (guid == IsdbTNetworkType) return $"ISDB-T ({guid:B})";
        if (guid == ClsidDvbTNetworkProvider) return $"DVB-T ({guid:B})";
        if (guid == IsdbSNetworkType) return $"ISDB-S ({guid:B})";
        if (guid == DvbSNetworkType) return $"DVB-S ({guid:B})";
        if (guid == DvbCNetworkType) return $"DVB-C ({guid:B})";
        if (guid == AtscNetworkType) return $"ATSC ({guid:B})";
        return $"Desconhecido ({guid:B})";
    }
}
