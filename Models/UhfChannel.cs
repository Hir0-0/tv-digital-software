namespace BdaSignalRadar.Models;

/// <summary>
/// Brazilian UHF digital TV (ISDB-Tb) channel table: channels 14 through 51.
/// Center frequency = 473143 kHz + (Channel - 14) * 6000 kHz (1/7 MHz offset included).
/// </summary>
public sealed record UhfChannel(int Number, int FrequencyKHz)
{
    public const int MinChannel = 14;
    public const int MaxChannel = 51;
    public const int BaseFrequencyKHz = 473143;
    public const int StepKHz = 6000;
    public const int BandwidthMHz = 6;

    public double FrequencyMHz => FrequencyKHz / 1000.0;

    public string DisplayLabel => $"CH {Number:D2}  —  {FrequencyKHz:N0} kHz ({FrequencyMHz:F3} MHz)";

    public override string ToString() => DisplayLabel;

    public static IReadOnlyList<UhfChannel> AllChannels { get; } = BuildTable();

    public static int ChannelToFrequencyKHz(int channel) =>
        BaseFrequencyKHz + (channel - MinChannel) * StepKHz;

    public static UhfChannel? FindByFrequency(int frequencyKHz)
    {
        foreach (var ch in AllChannels)
        {
            if (Math.Abs(ch.FrequencyKHz - frequencyKHz) <= 200)
                return ch;
        }
        return null;
    }

    private static IReadOnlyList<UhfChannel> BuildTable()
    {
        var list = new List<UhfChannel>(MaxChannel - MinChannel + 1);
        for (int ch = MinChannel; ch <= MaxChannel; ch++)
        {
            list.Add(new UhfChannel(ch, ChannelToFrequencyKHz(ch)));
        }
        return list;
    }
}
