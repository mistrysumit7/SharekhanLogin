using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>One price update: the scrip code and/or key it belongs to, and the last traded price.</summary>
internal readonly record struct Tick(string? Code, string? Key, decimal Ltp)
{
    /// <summary>The scrip code, taken from the key (e.g. "NF37833" gives "37833") when no separate code was sent.</summary>
    public string? ResolvedCode => Code ?? (Key is { Length: > 2 } key ? key[2..] : null);
}

/// <summary>
/// Pulls (instrument, LTP) pairs out of a socket message. The tick layout isn't documented in Sharekhan's SDKs,
/// so this walks the JSON and treats any object with an ltp-like field as a tick, reading the instrument from a
/// scripCode-like field or a key such as "NF37833".
/// </summary>
internal static class TickParser
{
    private static readonly string[] LtpNames = { "ltp", "lastTradedPrice", "lastPrice", "lp" };
    private static readonly string[] CodeNames = { "scripCode", "symbolToken", "token", "instrumentToken" };
    private static readonly string[] KeyNames = { "key", "scripKey", "instrumentKey", "exchangeKey" };
    private static readonly Regex KeyPattern = new(@"^[A-Z]{2}[0-9]+$", RegexOptions.Compiled);

    public static List<Tick> Parse(string message)
    {
        var ticks = new List<Tick>();

        try
        {
            using JsonDocument document = JsonDocument.Parse(message);
            Walk(document.RootElement, ticks);
        }
        catch (JsonException)
        {
            // Not JSON (for example "pong"); no ticks.
        }

        return ticks;
    }

    private static void Walk(JsonElement root, List<Tick> ticks)
    {
        var queue = new Queue<JsonElement>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            JsonElement element = queue.Dequeue();

            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    queue.Enqueue(item);
                }
                continue;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            decimal? ltp = null;
            string? code = null;
            string? key = null;

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (ltp is null && Matches(LtpNames, property.Name))
                {
                    ltp = ReadDecimal(property.Value);
                }
                else if (code is null && Matches(CodeNames, property.Name))
                {
                    code = ReadCode(property.Value);
                }
                else if (key is null && Matches(KeyNames, property.Name))
                {
                    string? candidate = ReadString(property.Value)?.ToUpperInvariant();
                    if (candidate is not null && KeyPattern.IsMatch(candidate))
                    {
                        key = candidate;
                    }
                }
            }

            if (ltp is not null)
            {
                ticks.Add(new Tick(code, key, ltp.Value));
                continue;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    queue.Enqueue(property.Value);
                }
                else if (property.Value.ValueKind == JsonValueKind.String)
                {
                    // Some feeds wrap the payload as a JSON string inside the message.
                    string? text = property.Value.GetString();
                    if (text is not null && text.TrimStart().StartsWith('{'))
                    {
                        ticks.AddRange(Parse(text));
                    }
                }
            }
        }
    }

    private static bool Matches(string[] names, string name) =>
        names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string? ReadString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    private static decimal? ReadDecimal(JsonElement value) =>
        decimal.TryParse(ReadString(value), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number)
            ? number
            : null;

    /// <summary>"37833", 37833 and "37833.0" all become "37833".</summary>
    private static string? ReadCode(JsonElement value)
    {
        string? text = ReadString(value);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number)
            ? decimal.Truncate(number).ToString(CultureInfo.InvariantCulture)
            : text.Trim();
    }
}
