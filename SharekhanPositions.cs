using System.Globalization;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>What Sharekhan's positions call shows for one option contract.</summary>
/// <param name="Readable">False when the answer could not be worked out; <paramref name="Detail"/> says why.</param>
/// <param name="NetUnits">Bought minus sold, in the units the response uses; a short position is negative, nothing is 0.</param>
/// <param name="Detail">Short text for the console (how many rows, what was seen).</param>
internal sealed record SharekhanNet(bool Readable, decimal NetUnits, string Detail);

/// <summary>
/// Works out the net quantity held in one option contract from the body of Sharekhan's positions call (GET /trades/{customerId}).
/// No Sharekhan SDK documents that response, so, as with the scrip master, the field names are matched loosely and anything
/// that cannot be understood is reported as unreadable instead of being guessed at (the caller then sends no closing order).
///
/// Understood row shapes (field names are matched ignoring case and punctuation):
///   * a net or position row:   a net quantity field, or buy and sell quantity fields (bought minus sold);
///   * a trade row:             a side field (B / S ...) and a quantity field; buys add, sells subtract.
/// A row belongs to the contract when its scrip code matches; with no scrip code, when its strike, option type and expiry fields
/// match, or when its trading symbol spells the contract (for example "NIFTY 01Dec2026 CE 26100"). Rows of other segments
/// (cash shares can reuse small scrip codes) are ignored.
/// </summary>
internal static class SharekhanPositions
{
    private static readonly string[] CodeFields = { "scripCode", "symbolToken", "token", "instrumentToken", "exchangeToken" };
    private static readonly string[] SymbolFields = { "tradingSymbol", "symbol", "scripName", "symbolName", "instrumentName" };
    private static readonly string[] ExchangeFields = { "exchange", "exch", "exchangeCode", "segment" };
    private static readonly string[] StrikeFields = { "strikePrice", "strike", "strikeRate" };
    private static readonly string[] TypeFields = { "optionType", "optType", "cpType" };
    private static readonly string[] ExpiryFields = { "expiry", "expiryDate", "expDate", "expiryDt", "maturityDate" };
    private static readonly string[] NetFields = { "netQty", "netQuantity", "netPositionQty", "netPosition", "netQtyDay", "netPos" };
    private static readonly string[] BuyFields = { "buyQty", "buyQuantity", "totalBuyQty", "dayBuyQty", "buyQtyDay" };
    private static readonly string[] SellFields = { "sellQty", "sellQuantity", "totalSellQty", "daySellQty", "sellQtyDay" };
    private static readonly string[] SideFields = { "transactionType", "buySell", "buyOrSell", "side", "tradeType" };
    private static readonly string[] QuantityFields = { "tradedQty", "tradeQty", "executedQty", "execQty", "filledQty", "quantity", "qty" };

    /// <summary>Segments that are certainly not NSE F&amp;O; a row naming one of them is somebody else's scrip.</summary>
    private static readonly HashSet<string> OtherSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "NC", "BC", "NSE", "BSE", "NSECM", "BSECM", "CASH", "MX", "MCX", "RN", "NCDEX"
    };

    private static readonly string[] DateFormats =
    {
        "dd-MMM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "dd-MM-yyyy", "ddMMMyyyy", "dd MMM yyyy", "yyyyMMdd",
        "d-MMM-yyyy", "dd-MMM-yy", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "dd-MMM-yyyy HH:mm:ss"
    };

    public static SharekhanNet Net(string body, OptionContract contract, string underlying)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return new SharekhanNet(false, 0, "the response is not JSON");
        }

        using (document)
        {
            List<JsonElement>? rows = FindRows(document.RootElement, out bool sawEmptyList);
            if (rows is null)
            {
                // An empty list (or an empty "data") is how an account with no trades answers.
                return sawEmptyList || HasEmptyData(document.RootElement)
                    ? new SharekhanNet(true, 0, "the account shows no trades")
                    : new SharekhanNet(false, 0, "no list of positions found in the response");
            }

            int recognised = 0, matched = 0;
            decimal net = 0;
            var symbolsSeen = new List<string>();
            string firstFields = string.Join(", ", rows[0].EnumerateObject().Select(p => p.Name));

            foreach (JsonElement row in rows)
            {
                Dictionary<string, string> map = ToMap(row);
                string? code = Get(map, CodeFields);
                string? symbol = Get(map, SymbolFields);
                if (code is null && symbol is null)
                {
                    continue;
                }

                recognised++;
                if (symbol is not null && symbolsSeen.Count < 3 && !symbolsSeen.Contains(symbol))
                {
                    symbolsSeen.Add(symbol);
                }

                if (!IsFnoRow(map))
                {
                    continue;
                }

                bool? isContract = IsContract(map, code, symbol, contract, underlying);
                if (isContract is null)
                {
                    // Better to say "cannot tell" than to call a position that may be ours "nothing held".
                    return new SharekhanNet(false, 0,
                        $"a row names only \"{symbol}\" with no strike, option type and expiry, so I cannot tell which contract it is");
                }

                if (isContract == false)
                {
                    continue;
                }

                matched++;
                if (!TryQuantity(map, out decimal quantity))
                {
                    string fields = string.Join(", ", row.EnumerateObject().Select(p => p.Name));
                    return new SharekhanNet(false, 0, $"a row for this contract has no quantity I can read (fields: {fields})");
                }

                net += quantity;
            }

            if (recognised == 0)
            {
                return new SharekhanNet(false, 0, $"the rows have no scrip code or trading symbol I can read (fields: {firstFields})");
            }

            return new SharekhanNet(true, net, matched == 0
                ? $"{rows.Count} row(s), none is this contract{(symbolsSeen.Count > 0 ? " (e.g. " + string.Join(", ", symbolsSeen) + ")" : "")}"
                : $"{matched} row(s) for this contract");
        }
    }

    // ---- which rows ------------------------------------------------------------------------------------------------------

    private static bool IsFnoRow(Dictionary<string, string> map)
    {
        string? exchange = Get(map, ExchangeFields);
        return exchange is null || !OtherSegments.Contains(exchange.Trim());
    }

    /// <summary>True / false when the row is / is not this contract; null when the row cannot be told apart (only the underlying is named).</summary>
    private static bool? IsContract(
        Dictionary<string, string> map, string? code, string? symbol, OptionContract contract, string underlying)
    {
        if (code is not null)
        {
            return SameCode(code, contract.Code);
        }

        // No scrip code: separate strike / type / expiry fields when the row has all three ...
        if (decimal.TryParse(Get(map, StrikeFields), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal strike) &&
            ReadType(map) is string type &&
            ReadDate(Get(map, ExpiryFields)) is DateTime expiry)
        {
            return strike == contract.Strike && type == contract.Type && expiry.Date == contract.Expiry.Date &&
                   (symbol is null || Compact(symbol).StartsWith(Compact(underlying), StringComparison.Ordinal));
        }

        // ... otherwise the trading symbol has to spell the whole contract.
        if (symbol is not null && Compact(symbol) == Compact(underlying))
        {
            return null;
        }

        return symbol is not null && SymbolSpells(symbol, contract, underlying);
    }

    private static bool SameCode(string a, string b) =>
        long.TryParse(a.Trim(), out long x) && long.TryParse(b.Trim(), out long y)
            ? x == y
            : string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SymbolSpells(string symbol, OptionContract contract, string underlying)
    {
        string text = Compact(symbol);
        string strike = contract.Strike.ToString("0.##", CultureInfo.InvariantCulture);
        var spellings = new HashSet<string>();

        // The master's own trading symbol, unless it is only the underlying (every contract would match that).
        string own = Compact(contract.TradingSymbol);
        if (own != Compact(underlying))
        {
            spellings.Add(own);
        }

        foreach (string date in new[] { contract.Expiry.ToString("ddMMMyyyy", CultureInfo.InvariantCulture), contract.Expiry.ToString("ddMMMyy", CultureInfo.InvariantCulture) })
        {
            spellings.Add(Compact($"{underlying}{date}{contract.Type}{strike}"));
            spellings.Add(Compact($"{underlying}{date}{strike}{contract.Type}"));
        }

        // Monthly style: NIFTY26DEC24100CE.
        spellings.Add(Compact($"{underlying}{contract.Expiry.ToString("yyMMM", CultureInfo.InvariantCulture)}{strike}{contract.Type}"));

        return spellings.Contains(text);
    }

    // ---- how many ----------------------------------------------------------------------------------------------------------

    private static bool TryQuantity(Dictionary<string, string> map, out decimal quantity)
    {
        if (Number(map, NetFields) is decimal netQuantity)
        {
            quantity = netQuantity;
            return true;
        }

        decimal? bought = Number(map, BuyFields), sold = Number(map, SellFields);
        if (bought is not null || sold is not null)
        {
            quantity = (bought ?? 0) - (sold ?? 0);
            return true;
        }

        string? side = Get(map, SideFields);
        if (side is not null && Number(map, QuantityFields) is decimal traded)
        {
            switch (side.Trim().ToUpperInvariant())
            {
                case "B" or "BUY" or "BM":
                    quantity = traded;
                    return true;
                case "S" or "SELL" or "SM" or "SAM":
                    quantity = -traded;
                    return true;
            }
        }

        quantity = 0;
        return false;
    }

    // ---- reading the JSON --------------------------------------------------------------------------------------------------

    /// <summary>The first non-empty list of objects anywhere in the response (breadth first).</summary>
    private static List<JsonElement>? FindRows(JsonElement root, out bool sawEmptyList)
    {
        sawEmptyList = false;
        var queue = new Queue<JsonElement>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            JsonElement element = queue.Dequeue();
            if (element.ValueKind == JsonValueKind.Array)
            {
                if (element.GetArrayLength() == 0)
                {
                    sawEmptyList = true;
                }
                else if (element[0].ValueKind == JsonValueKind.Object)
                {
                    return element.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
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

    private static bool HasEmptyData(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("data", out JsonElement data) &&
        (data.ValueKind == JsonValueKind.Null ||
         (data.ValueKind == JsonValueKind.Object && !data.EnumerateObject().Any()));

    private static Dictionary<string, string> ToMap(JsonElement row)
    {
        var map = new Dictionary<string, string>();
        foreach (JsonProperty property in row.EnumerateObject())
        {
            string? value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                map.TryAdd(Compact(property.Name), value.Trim());
            }
        }

        return map;
    }

    private static string? Get(Dictionary<string, string> map, string[] fields)
    {
        foreach (string field in fields)
        {
            if (map.TryGetValue(Compact(field), out string? value))
            {
                return value;
            }
        }

        return null;
    }

    private static decimal? Number(Dictionary<string, string> map, string[] fields) =>
        decimal.TryParse(Get(map, fields), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal value)
            ? value
            : null;

    private static string? ReadType(Dictionary<string, string> map) =>
        Get(map, TypeFields)?.Trim().ToUpperInvariant() switch
        {
            "CE" or "CALL" or "C" => "CE",
            "PE" or "PUT" or "P" => "PE",
            _ => null
        };

    private static DateTime? ReadDate(string? text) =>
        text is not null && DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)
            ? date
            : null;

    /// <summary>Upper case letters and digits only: "NIFTY 01Dec2026 CE 26100" becomes "NIFTY01DEC2026CE26100".</summary>
    private static string Compact(string text) =>
        new string(text.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
}