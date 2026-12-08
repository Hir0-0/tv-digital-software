using BdaSignalRadar.Models;
using DirectShowLib;

namespace BdaSignalRadar.Bda;

/// <summary>
/// Enumerates BDA Network Tuners (KSCATEGORY_BDA_NETWORK_TUNER) and BDA Receiver Components.
/// </summary>
public static class BdaDeviceEnumerator
{
    public static IReadOnlyList<BdaDeviceInfo> EnumerateTuners(Action<LogLevel, string, string, int?>? log = null)
    {
        var result = new List<BdaDeviceInfo>();

        try
        {
            log?.Invoke(
                LogLevel.Info,
                "ENUM",
                $"Enumerando dispositivos em KSCATEGORY_BDA_NETWORK_TUNER ({FilterCategory.BDASourceFiltersCategory:B})...",
                null);

            DsDevice[] devices = DsDevice.GetDevicesOfCat(FilterCategory.BDASourceFiltersCategory);

            for (int i = 0; i < devices.Length; i++)
            {
                DsDevice dev = devices[i];
                try
                {
                    var info = new BdaDeviceInfo
                    {
                        Index = i,
                        Name = string.IsNullOrWhiteSpace(dev.Name) ? $"BDA Tuner #{i}" : dev.Name.Trim(),
                        DevicePath = dev.DevicePath ?? string.Empty
                    };
                    result.Add(info);

                    log?.Invoke(
                        info.IsPreferredTarget ? LogLevel.Success : LogLevel.Info,
                        "ENUM",
                        $"[{i}] {info.Name}{(info.IsPreferredTarget ? " (ALVO DETECTADO)" : "")} | Path: {TruncatePath(info.DevicePath)}",
                        0);
                }
                finally
                {
                    dev.Dispose();
                }
            }

            if (result.Count == 0)
            {
                log?.Invoke(
                    LogLevel.Warning,
                    "ENUM",
                    "Nenhum dispositivo encontrado em KSCATEGORY_BDA_NETWORK_TUNER. Verifique se o adaptador USB está conectado e com driver BDA instalado.",
                    null);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke(
                LogLevel.Error,
                "ENUM",
                $"Falha ao enumerar tuners BDA: {ex.Message}",
                ex.HResult);
        }

        return result;
    }

    private static string TruncatePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "(sem device path)";
        return path.Length <= 88 ? path : path[..85] + "...";
    }
}
