using DirectShowLib;

namespace BdaSignalRadar.Bda;

/// <summary>
/// Translates COM / DirectShow / BDA HRESULT codes into readable names for diagnostic logs.
/// </summary>
public static class HResultHelper
{
    public static string GetName(int hr) => unchecked((uint)hr) switch
    {
        0x00000000 => "S_OK",
        0x00000001 => "S_FALSE",
        0x80004001 => "E_NOTIMPL",
        0x80004002 => "E_NOINTERFACE",
        0x80004003 => "E_POINTER",
        0x80004004 => "E_ABORT",
        0x80004005 => "E_FAIL",
        0x8000FFFF => "E_UNEXPECTED",
        0x80040154 => "REGDB_E_CLASSNOTREG",
        0x80040200 => "VFW_E_INVALIDMEDIATYPE",
        0x80040204 => "VFW_E_ALREADY_CONNECTED",
        0x80040207 => "VFW_E_NO_ACCEPTABLE_TYPES",
        0x80040209 => "VFW_E_NOT_CONNECTED",
        0x80040216 => "VFW_E_NOT_FOUND",
        0x80040217 => "VFW_E_CANNOT_CONNECT",
        0x80040218 => "VFW_E_CANNOT_RENDER",
        0x80040227 => "VFW_E_WRONG_STATE",
        0x80070002 => "ERROR_FILE_NOT_FOUND",
        0x80070005 => "E_ACCESSDENIED (dispositivo em uso ou permissao negada)",
        0x8007001F => "ERROR_GEN_FAILURE (falha de hardware/driver)",
        0x80070057 => "E_INVALIDARG (parametro recusado pelo driver)",
        0x800700AA => "ERROR_BUSY (tuner ocupado por outro processo)",
        0x80070490 => "ERROR_NOT_FOUND (propriedade/no BDA nao encontrado)",
        0x80070492 => "ERROR_SET_NOT_FOUND (property set BDA nao suportado)",
        0x800705AA => "ERROR_NO_SYSTEM_RESOURCES",
        _ => TryDirectShowErrorText(hr)
    };

    private static string TryDirectShowErrorText(int hr)
    {
        try
        {
            string? text = DsError.GetErrorText(hr);
            if (!string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }
        catch
        {
            // Safe fallback on non-Windows or missing quartz.dll
        }

        return hr >= 0 ? "SUCCEEDED" : "COM_ERROR";
    }
}
