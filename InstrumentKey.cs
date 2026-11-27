using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>
/// Sharekhan identifies an instrument on the socket as exchange code + scrip code, e.g. "NC22"
/// (that is the format in the SDK samples: NC22, NF37833, MX253461, RN7719). NSE cash is "NC".
/// </summary>
internal static class InstrumentKey
{
    public const string NseCash = "NC";

    /// <summary>NSE futures and options (NIFTY options live here).</summary>
    public const string NseFno = "NF";

    public static string FromCode(string scripCode) => NseCash + scripCode;

    /// <summary>
    /// Recognises input that needs no lookup: a bare scrip code ("2885") or an NSE key ("NC2885").
    /// Anything else (a symbol such as RELIANCE) has to be resolved through the scrip master.
    /// </summary>
    public static bool TryParseDirect(string input, out string key)
    {
        string text = input.Trim().ToUpperInvariant();

        if (Regex.IsMatch(text, @"^NC[0-9]+$"))
        {
            key = text;
            return true;
        }

        if (Regex.IsMatch(text, @"^[0-9]+$"))
        {
            key = FromCode(text);
            return true;
        }

        key = "";
        return false;
    }
}
