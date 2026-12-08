using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BdaSignalRadar.Models;

namespace BdaSignalRadar.Services;

/// <summary>
/// Exports Quick Scan results and BDA diagnostic logs to local JSON or CSV files.
/// </summary>
public static class ReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void ExportJson(string filePath, ExportReport report)
    {
        string json = JsonSerializer.Serialize(report, JsonOptions);
        File.WriteAllText(filePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static void ExportCsv(string filePath, ExportReport report)
    {
        var sb = new StringBuilder();

        // Metadata header
        sb.AppendLine("# BDA Signal Radar - Relatorio de Diagnostico");
        sb.AppendLine($"# ExportadoEm,{EscapeCsv(report.ExportedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}");
        sb.AppendLine($"# Dispositivo,{EscapeCsv(report.SelectedDevice)}");
        sb.AppendLine($"# NetworkProvider,{EscapeCsv(report.NetworkProviderMode)}");
        sb.AppendLine($"# UltimaFrequenciaKHz,{report.LastFrequencyKHz?.ToString(CultureInfo.InvariantCulture) ?? ""}");
        sb.AppendLine($"# PicoQualidadePercent,{report.PeakQualityPercent}");
        sb.AppendLine($"# PicoForcaRaw,{report.PeakRawStrength}");
        sb.AppendLine();

        // Section 1: Quick Scan results
        sb.AppendLine("[VARREDURA_UHF]");
        sb.AppendLine("Canal,FrequenciaKHz,PicoQualidadePercent,PicoForcaRaw,PicoForcaNormPercent,SignalPresent,SignalLocked,Status,Amostras,TuneHResult,Timestamp");
        foreach (var r in report.ScanResults)
        {
            sb.AppendLine(string.Join(",",
                r.Channel.ToString(CultureInfo.InvariantCulture),
                r.FrequencyKHz.ToString(CultureInfo.InvariantCulture),
                r.PeakQualityPercent.ToString(CultureInfo.InvariantCulture),
                r.PeakRawStrength.ToString(CultureInfo.InvariantCulture),
                r.PeakStrengthNormalized.ToString("F1", CultureInfo.InvariantCulture),
                r.AnySignalPresent ? "true" : "false",
                r.AnySignalLocked ? "true" : "false",
                EscapeCsv(r.StatusText),
                r.SamplesCollected.ToString(CultureInfo.InvariantCulture),
                $"0x{r.TuneHResult:X8}",
                EscapeCsv(r.ScannedAt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))));
        }

        sb.AppendLine();

        // Section 2: Diagnostic log
        sb.AppendLine("[LOG_DIAGNOSTICO_BDA]");
        sb.AppendLine("Timestamp,Nivel,Etapa,Mensagem,HResultHex,HResultNome");
        foreach (var entry in report.DiagnosticLogs)
        {
            sb.AppendLine(string.Join(",",
                EscapeCsv(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)),
                entry.Level.ToString(),
                EscapeCsv(entry.Stage),
                EscapeCsv(entry.Message),
                entry.HResult.HasValue ? $"0x{entry.HResult.Value:X8}" : "",
                EscapeCsv(entry.HResultName ?? "")));
        }

        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string EscapeCsv(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }
}
