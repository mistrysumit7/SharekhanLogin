using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>One option contract from the NSE F&amp;O scrip master.</summary>
public sealed record OptionContract(string Code, string TradingSymbol, DateTime Expiry, decimal Strike, string Type)
{
    /// <summary>Socket key, e.g. NF37833.</summary>
    public string Key => InstrumentKey.NseFno + Code;
}

/// <summary>
/// Reads option contracts for one underlying out of the /master/NF response. As with the cash master, no Sharekhan
/// SDK documents the field names, so they are matched loosely; if nothing matches, the error lists the fields found.
/// </summary>
internal static class OptionMaster
{
    private static readonly string[] UnderlyingFields =
        { "symbol", "tradingSymbol", "symbolName", "underlying", "underlyingSymbol", "scripName", "name" };

    private static readonly string[] TradingSymbolFields = { "tradingSymbol", "symbol", "scripName", "symbolName" };
    private static readonly string[] CodeFields = { "scripCode", "symbolToken", "token", "instrumentToken", "exchangeToken" };
    private static readonly string[] ExpiryFields = { "expiry", "expiryDate", "expDate", "expiryDt", "maturityDate" };
    private static readonly string[] StrikeFields = { "strikePrice", "strike", "strikeRate" };
    private static readonly string[] TypeFields = { "optionType", "optType", "cpType", "instrumentType", "scripType" };

    private static readonly string[] DateFormats =
    {
        "dd-MMM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "dd-MM-yyyy", "ddMMMyyyy", "dd MMM yyyy", "yyyyMMdd",
        "d-MMM-yyyy", "dd-MMM-yy", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "dd-MMM-yyyy HH:mm:ss"
    };

    public static List<OptionContract> Parse(string body, string underlying)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The F&O scrip master response is not valid JSON.", ex);
        }

        using (document)
        {
            JsonElement? records = FindRecords(document.RootElement);
            if (records is null)
            {
                throw new FormatException("The F&O scrip master response did not contain a list of instruments.");
            }

            var contracts = new List<OptionContract>();
            int matchedUnderlying = 0;
            string firstFields = "";
            string underlyingFields = "";

            foreach (JsonElement record in records.Value.EnumerateArray())
            {
                if (record.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                Dictionary<string, string> map = ToMap(record);

                if (firstFields.Length == 0)
                {
                    firstFields = string.Join(", ", record.EnumerateObject().Select(p => p.Name));
                }

                if (!MatchesUnderlying(map, underlying))
                {
                    continue;
                }

                matchedUnderlying++;
                if (underlyingFields.Length == 0)
                {
                    underlyingFields = string.Join(", ", record.EnumerateObject().Select(p => p.Name));
                }

                string? tradingSymbol = Get(map, TradingSymbolFields);
                string? code = Get(map, CodeFields);
                string? type = ReadType(map, tradingSymbol);
                DateTime? expiry = ParseExpiry(Get(map, ExpiryFields));
                decimal? strike = ParseDecimal(Get(map, StrikeFields));

                if (code is null || type is null || expiry is null || strike is null)
                {
                    continue; // futures, or a record missing something we need
                }

                contracts.Add(new OptionContract(
                    NormalizeCode(code), tradingSymbol ?? underlying, expiry.Value, strike.Value, type));
            }

            if (contracts.Count == 0)
            {
                throw new FormatException(
                    $"No {underlying} option contracts could be read from the F&O scrip master " +
                    $"({matchedUnderlying} records matched the underlying). Fields in the first {underlying} record: " +
                    $"{(underlyingFields.Length > 0 ? underlyingFields : "(none matched; first record fields: " + firstFields + ")")}. " +
                    "Add the real field spellings to OptionMaster.cs.");
            }

            return contracts;
        }
    }

    private static JsonElement? FindRecords(JsonElement root)
    {
        var queue = new Queue<JsonElement>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            JsonElement element = queue.Dequeue();

            if (element.ValueKind == JsonValueKind.Array)
            {
                if (element.GetArrayLength() > 0 && element[0].ValueKind == JsonValueKind.Object)
                {
                    return element;
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    queue.Enqueue(property.Value);
                }
            }
        }

        return null;
    }

    private static Dictionary<string, string> ToMap(JsonElement record)
    {
        var map = new Dictionary<string, string>();

        foreach (JsonProperty property in record.EnumerateObject())
        {
            string? value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                map.TryAdd(Normalize(property.Name), value.Trim());
            }
        }

        return map;
    }

    private static string? Get(Dictionary<string, string> map, string[] fields)
    {
        foreach (string field in fields)
        {
            if (map.TryGetValue(Normalize(field), out string? value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>Exact "NIFTY" in a name field, or a trading symbol such as "NIFTY25NOV24000CE" (NIFTY then a digit).</summary>
    private static bool MatchesUnderlying(Dictionary<string, string> map, string underlying)
    {
        foreach (string field in UnderlyingFields)
        {
            if (map.TryGetValue(Normalize(field), out string? value) &&
                value.Equals(underlying, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string prefix = "^" + Regex.Escape(underlying) + "[0-9]";
        foreach (string field in TradingSymbolFields)
        {
            if (map.TryGetValue(Normalize(field), out string? value) &&
                Regex.IsMatch(value, prefix, RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadType(Dictionary<string, string> map, string? tradingSymbol)
    {
        foreach (string field in TypeFields)
        {
            if (!map.TryGetValue(Normalize(field), out string? value))
            {
                continue;
            }

            switch (value.ToUpperInvariant())
            {
                case "CE" or "CALL" or "C": return "CE";
                case "PE" or "PUT" or "P": return "PE";
            }
        }

        if (tradingSymbol is not null && tradingSymbol.Any(char.IsDigit))
        {
            if (tradingSymbol.EndsWith("CE", StringComparison.OrdinalIgnoreCase)) return "CE";
            if (tradingSymbol.EndsWith("PE", StringComparison.OrdinalIgnoreCase)) return "PE";
        }

        return null;
    }

    private static DateTime? ParseExpiry(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            return date.Date;
        }

        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
        {
            // Unix epoch in milliseconds or seconds; expiry dates are IST calendar days.
            if (number > 100_000_000_000)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(number).UtcDateTime.AddHours(5.5).Date;
            }

            if (number > 1_000_000_000)
            {
                return DateTimeOffset.FromUnixTimeSeconds(number).UtcDateTime.AddHours(5.5).Date;
            }
        }

        return null;
    }

    private static decimal? ParseDecimal(string? text) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) ? number : null;

    private static string Normalize(string name) =>
        name.Replace("_", "").Replace("-", "").ToLowerInvariant();

    private static string NormalizeCode(string code) =>
        decimal.TryParse(code, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) &&
        number == decimal.Truncate(number)
            ? decimal.Truncate(number).ToString(CultureInfo.InvariantCulture)
            : code;
}
