using System.Globalization;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>One tradable instrument from Sharekhan's scrip master.</summary>
public sealed record Scrip(string Symbol, string Code, string? Name, string? Series);

/// <summary>
/// Parses the /master/{exchange} response into scrips and searches them by symbol.
/// None of Sharekhan's SDKs show a sample master response, so field names are matched loosely
/// (case-insensitive, ignoring '_' and '-', several spellings). If nothing matches, the error lists the
/// fields that were actually returned so the spelling can be added in one place.
/// </summary>
public static class ScripMaster
{
    private static readonly string[] SymbolFields =
        { "tradingSymbol", "symbol", "symbolName", "scripName", "scripSymbol" };

    private static readonly string[] CodeFields =
        { "scripCode", "symbolToken", "token", "instrumentToken", "exchangeToken" };

    private static readonly string[] NameFields =
        { "companyName", "scripName", "name", "description" };

    private static readonly string[] SeriesFields =
        { "series", "instrumentType" };

    public static List<Scrip> Parse(string body)
    {
        using JsonDocument document = ParseJson(body);

        JsonElement? records = FindRecords(document.RootElement);
        if (records is null)
        {
            throw new FormatException("The scrip master response did not contain a list of instruments.");
        }

        var scrips = new List<Scrip>();
        string firstRecordFields = "";

        foreach (JsonElement record in records.Value.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (firstRecordFields.Length == 0)
            {
                firstRecordFields = string.Join(", ", record.EnumerateObject().Select(p => p.Name));
            }

            string? symbol = Pick(record, SymbolFields);
            string? code = Pick(record, CodeFields);
            if (symbol is null || code is null)
            {
                continue;
            }

            scrips.Add(new Scrip(symbol, NormalizeCode(code), Pick(record, NameFields), Pick(record, SeriesFields)));
        }

        if (scrips.Count == 0)
        {
            throw new FormatException(
                "Couldn't find a symbol and a scrip code in the scrip master records " +
                $"(fields returned: {firstRecordFields}). Enter the scrip code directly instead, e.g. 2885.");
        }

        return scrips;
    }

    /// <summary>
    /// Finds instruments for a user's text: exact symbol match first, then symbols starting with it,
    /// then symbols or company names containing it. Duplicate scrip codes are collapsed.
    /// </summary>
    public static (List<Scrip> Matches, bool Exact) Search(IReadOnlyList<Scrip> scrips, string query, int max = 10)
    {
        string text = query.Trim();
        if (text.Length == 0)
        {
            return (new List<Scrip>(), false);
        }

        List<Scrip> exact = scrips
            .Where(s => s.Symbol.Equals(text, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(s => s.Code)
            .ToList();
        if (exact.Count > 0)
        {
            return (exact, true);
        }

        List<Scrip> prefix = scrips
            .Where(s => s.Symbol.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(s => s.Code)
            .Take(max)
            .ToList();
        if (prefix.Count > 0)
        {
            return (prefix, false);
        }

        List<Scrip> contains = scrips
            .Where(s => s.Symbol.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                        (s.Name?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false))
            .DistinctBy(s => s.Code)
            .Take(max)
            .ToList();

        return (contains, false);
    }

    private static JsonDocument ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The scrip master response is not valid JSON.", ex);
        }
    }

    /// <summary>The first array of objects, searched breadth-first: the root itself, "data", or anywhere nested.</summary>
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

    private static string? Pick(JsonElement record, string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            string wanted = Normalize(candidate);

            foreach (JsonProperty property in record.EnumerateObject())
            {
                if (Normalize(property.Name) != wanted)
                {
                    continue;
                }

                string? value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.GetRawText(),
                    _ => null
                };

                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return null;
    }

    private static string Normalize(string name) =>
        name.Replace("_", "").Replace("-", "").ToLowerInvariant();

    /// <summary>"2885.0" becomes "2885", so the socket key comes out as NC2885.</summary>
    private static string NormalizeCode(string code) =>
        decimal.TryParse(code, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) &&
        number == decimal.Truncate(number)
            ? decimal.Truncate(number).ToString(CultureInfo.InvariantCulture)
            : code;
}
