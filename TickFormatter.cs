using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// One-line rendering of a socket message. The tick layout isn't documented in any Sharekhan SDK, so the raw
/// message is always shown; a price is pulled out in front of it only when a recognisable field is present.
/// </summary>
internal static class TickFormatter
{
    private const int MaxRawLength = 400;

    private static readonly string[] LtpNames = { "ltp", "lastTradedPrice", "lastPrice", "lp" };

    public static string Format(string message)
    {
        string raw = message.Length > MaxRawLength ? message[..MaxRawLength] + "..." : message;
        string? ltp = TryFindLtp(message);

        return ltp is null ? raw : $"LTP {ltp}   {raw}";
    }

    internal static string? TryFindLtp(string message)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(message);

            var queue = new Queue<JsonElement>();
            queue.Enqueue(document.RootElement);

            while (queue.Count > 0)
            {
                JsonElement element = queue.Dequeue();

                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        queue.Enqueue(item);
                    }
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        if (IsLtpName(property.Name) &&
                            (property.Value.ValueKind == JsonValueKind.Number ||
                             property.Value.ValueKind == JsonValueKind.String))
                        {
                            string? value = property.Value.ValueKind == JsonValueKind.Number
                                ? property.Value.GetRawText()
                                : property.Value.GetString();

                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                return value;
                            }
                        }

                        queue.Enqueue(property.Value);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (for example a plain "pong"); show it as it is.
        }

        return null;
    }

    private static bool IsLtpName(string name)
    {
        foreach (string candidate in LtpNames)
        {
            if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
