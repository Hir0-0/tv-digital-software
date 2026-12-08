namespace BdaSignalRadar.Models;

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
    Debug
}

public sealed class DiagnosticLogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public LogLevel Level { get; init; }
    public string Stage { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int? HResult { get; init; }
    public string? HResultName { get; init; }

    public string FormattedLine
    {
        get
        {
            string lvl = Level switch
            {
                LogLevel.Success => "OK  ",
                LogLevel.Warning => "WARN",
                LogLevel.Error => "ERR ",
                LogLevel.Debug => "DBG ",
                _ => "INFO"
            };

            string hrPart = HResult.HasValue
                ? $" [HR=0x{HResult.Value:X8}{(string.IsNullOrEmpty(HResultName) ? "" : $" {HResultName}")}]"
                : string.Empty;

            return $"[{Timestamp:HH:mm:ss.fff}] [{lvl}] [{Stage}] {Message}{hrPart}";
        }
    }
}
