using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>
/// Lets the user paste either the full redirected URL or just the request token.
/// Sharekhan's docs and SDKs don't name the redirect query parameter, so any parameter that looks like
/// "request_token" / "requestToken" is accepted; otherwise the error lists the parameters that were found.
/// </summary>
internal static class RequestTokenParser
{
    public static string Extract(string input)
    {
        string text = input.Trim().Trim('"', '\'');

        // Valid Base64 / URL-safe Base64 never contains '?', '&' or "://", and '=' only appears as trailing padding,
        // so these checks cleanly separate a pasted URL / query string from a bare token.
        bool looksLikeUrl =
            text.Contains("://") || text.Contains('?') || text.Contains('&') ||
            Regex.IsMatch(text, @"^[A-Za-z_]+=[^=]");

        if (!looksLikeUrl)
        {
            return text;
        }

        int questionMark = text.IndexOf('?');
        string query = questionMark >= 0 ? text[(questionMark + 1)..] : text;

        int hash = query.IndexOf('#');
        if (hash >= 0)
        {
            query = query[..hash];
        }

        var foundKeys = new List<string>();
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            string key = pair[..separator];
            foundKeys.Add(key);

            if (key.Replace("_", "").Replace("-", "").Equals("requesttoken", StringComparison.OrdinalIgnoreCase))
            {
                // Returned still URL-encoded; SharekhanCrypto.Decrypt unescapes it.
                return pair[(separator + 1)..];
            }
        }

        string found = foundKeys.Count > 0 ? string.Join(", ", foundKeys) : "none";
        throw new FormatException(
            $"Couldn't find a request-token parameter in the pasted URL (parameters found: {found}). " +
            "Copy just the token value from the address bar and paste that instead.");
    }
}
