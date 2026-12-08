using System.Text.Json;

namespace BdaSignalRadar.Services;

public sealed class FmPresetSlot
{
    public int Slot { get; set; }
    public double FrequencyMHz { get; set; }
    public string Label { get; set; } = string.Empty;
}

/// <summary>
/// Persists the 6 favorite FM radio presets to local fm_presets.json.
/// </summary>
public static class FmPresetStore
{
    public const int SlotCount = 6;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "fm_presets.json");

    public static List<FmPresetSlot> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                var parsed = JsonSerializer.Deserialize<List<FmPresetSlot>>(json);
                if (parsed != null && parsed.Count == SlotCount)
                    return parsed;
            }
        }
        catch
        {
            // Fall through to defaults if corrupted
        }

        return CreateDefaults();
    }

    public static void Save(IReadOnlyList<FmPresetSlot> presets)
    {
        string json = JsonSerializer.Serialize(presets, JsonOptions);
        File.WriteAllText(FilePath, json);
    }

    private static List<FmPresetSlot> CreateDefaults() =>
    [
        new() { Slot = 1, FrequencyMHz = 89.1, Label = "FM 1" },
        new() { Slot = 2, FrequencyMHz = 92.5, Label = "FM 2" },
        new() { Slot = 3, FrequencyMHz = 95.5, Label = "FM 3" },
        new() { Slot = 4, FrequencyMHz = 98.5, Label = "FM 4" },
        new() { Slot = 5, FrequencyMHz = 102.1, Label = "FM 5" },
        new() { Slot = 6, FrequencyMHz = 105.7, Label = "FM 6" }
    ];
}
