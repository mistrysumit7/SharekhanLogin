using System.Globalization;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// One position with a non-zero net quantity (positive = long, negative = short).
/// ScripCode is null when the positions response doesn't carry one; ScripCodeLookup fills it in from the trading symbol.
/// </summary>
internal sealed record OpenPosition(
    string? ScripCode,
    string TradingSymbol,
    string? Exchange,
    string? ProductType,
    string? InstrumentType,
    string? OptionType,
    decimal? Strike,
    string? Expiry,
    decimal NetQty,
    decimal? Ltp)
{
    public bool IsBuy => NetQty > 0;

    public decimal AbsQty => Math.Abs(NetQty);

    /// <summary>Readable contract name for console output, e.g. "NIFTY 24000 CE 02/12/2026".</summary>
    public string Describe => OptionType is null ? TradingSymbol : $"{TradingSymbol} {Strike:0.##} {OptionType} {Expiry}";
}

/// <param name="RecordCount">Records in the response, open or closed.</param>
/// <param name="Open">Records with a non-zero net quantity that could be read.</param>
/// <param name="Problems">Records that could not be read, with the field names that were actually returned.</param>
internal sealed record PositionScan(int RecordCount, List<OpenPosition> Open, List<string> Problems);

/// <summary>
/// Turns the positions response into <see cref="OpenPosition"/>s. Sharekhan's docs don't publish a sample response,
/// so field names are matched loosely (case-insensitive, ignoring '_' and '-', several spellings), the same way
/// ScripMaster does it. A record that can't be understood is reported with its real field names and skipped:
/// this code never guesses a quantity, side or contract.
/// </summary>
internal static class PositionReader
{
    private static readonly string[] CodeFields = { "scripCode", "scripToken", "symbolToken", "token" };
    private static readonly string[] SymbolFields = { "tradingSymbol", "symbol", "symbolName", "scripName" };
    private static readonly string[] ExchangeFields = { "exchange", "exchangeCode", "exch" };
    private static readonly string[] ProductFields = { "productType", "product", "prodType" };
    private static readonly string[] InstrumentFields = { "instrumentType", "instrument" };
    private static readonly string[] OptionFields = { "optionType", "optType" };
    private static readonly string[] StrikeFields = { "strikePrice", "strike" };
    private static readonly string[] ExpiryFields = { "expiry", "expiryDate", "expiryDt" };
    private static readonly string[] NetQtyFields = { "netQty", "netQuantity", "netPosition", "netPos" };
    private static readonly string[] BuyQtyFields = { "buyQty", "buyQuantity", "totalBuyQty" };
    private static readonly string[] SellQtyFields = { "sellQty", "sellQuantity", "totalSellQty" };
    private static readonly string[] LtpFields = { "ltp", "lastTradedPrice", "lastPrice", "buyRate" };

    /// <exception cref="FormatException">The body is not JSON or holds no list of positions.</exception>
    public static PositionScan Scan(string body)
    {
        using JsonDocument document = ParseJson(body);

        JsonElement? records = FindRecords(document.RootElement) ??
            throw new FormatException("The positions response did not contain a list of positions.");

        var open = new List<OpenPosition>();
        var problems = new List<string>();
        int index = 0;

        foreach (JsonElement record in records.Value.EnumerateArray())
        {
            index++;
            if (record.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            decimal? net = PickNumber(record, NetQtyFields);
            if (net is null)
            {
                decimal? bought = PickNumber(record, BuyQtyFields);
                decimal? sold = PickNumber(record, SellQtyFields);
                if (bought is not null || sold is not null)
                {
                    net = (bought ?? 0m) - (sold ?? 0m);
                }
            }

            if (net is null)
            {
                problems.Add($"Position record {index}: no net quantity found (fields returned: {FieldNames(record)}).");
                continue;
            }

            if (net == 0m)
            {
                continue; // squared off, nothing open
            }

            string? code = Pick(record, CodeFields);
            string? symbol = Pick(record, SymbolFields);
            if (symbol is null)
            {
                problems.Add(
                    $"Position record {index}: open position without a trading symbol " +
                    $"(fields returned: {FieldNames(record)}).");
                continue;
            }

            decimal? strike = PickNumber(record, StrikeFields);
            string? option = Pick(record, OptionFields)?.ToUpperInvariant();

            open.Add(new OpenPosition(
                ScripCode: code is null ? null : NormalizeCode(code),
                TradingSymbol: symbol,
                Exchange: Pick(record, ExchangeFields),
                ProductType: Pick(record, ProductFields),
                InstrumentType: Pick(record, InstrumentFields),
                OptionType: option is "CE" or "PE" ? option : null,
                Strike: strike is > 0 ? strike : null, // -1 means "not an option"
                Expiry: Pick(record, ExpiryFields),
                NetQty: net.Value,
                Ltp: PickNumber(record, LtpFields)));
        }

        return new PositionScan(index, open, problems);
    }

    private static JsonDocument ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The positions response is not valid JSON.", ex);
        }
    }

    /// <summary>The shallowest array, even an empty one (an empty array means "no positions", not "bad response").</summary>
    private static JsonElement? FindRecords(JsonElement root)
    {
        var queue = new Queue<JsonElement>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            JsonElement element = queue.Dequeue();

            if (element.ValueKind == JsonValueKind.Array)
            {
                return element;
            }

            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    queue.Enqueue(property.Value);
                }
            }
        }

        return null;
    }

    private static string FieldNames(JsonElement record) =>
        string.Join(", ", record.EnumerateObject().Select(p => p.Name));

    internal static string? Pick(JsonElement record, string[] candidates)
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

    internal static decimal? PickNumber(JsonElement record, string[] candidates)
    {
        string? text = Pick(record, candidates);
        return text is not null &&
               decimal.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal value)
            ? value
            : null;
    }

    private static string Normalize(string name) =>
        name.Replace("_", "").Replace("-", "").ToLowerInvariant();

    /// <summary>"2885.0" becomes "2885".</summary>
    internal static string NormalizeCode(string code) =>
        decimal.TryParse(code, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) &&
        number == decimal.Truncate(number)
            ? decimal.Truncate(number).ToString(CultureInfo.InvariantCulture)
            : code;
}
