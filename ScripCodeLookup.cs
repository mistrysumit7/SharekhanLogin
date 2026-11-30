using System.Globalization;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Finds a scrip code from a trading symbol using Sharekhan's scrip master (/master/{exchange}). The master is
/// downloaded at most once per exchange per run and only when a code is actually missing.
///
/// A derivative symbol such as "NIFTY" is shared by every expiry, strike and CE/PE, so the contract details are used
/// to narrow the match. The lookup answers only when exactly ONE scrip code is left; zero or several matches return
/// null with the reason, and nothing is guessed.
/// </summary>
internal sealed class ScripCodeLookup
{
    private static readonly string[] SymbolFields = { "tradingSymbol", "symbol", "symbolName", "scripName", "scripSymbol" };
    private static readonly string[] CodeFields = { "scripCode", "symbolToken", "token", "instrumentToken", "exchangeToken" };
    private static readonly string[] ExpiryFields = { "expiry", "expiryDate", "expiryDt" };
    private static readonly string[] StrikeFields = { "strikePrice", "strike" };
    private static readonly string[] OptionFields = { "optionType", "optType" };

    private static readonly string[] ExpiryFormats =
    {
        "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss",
        "dd-MMM-yyyy", "dd MMM yyyy", "ddMMMyyyy", "dd-MMM-yy"
    };

    private readonly Func<string, Task<ApiResult>> _fetchMaster;
    private readonly Dictionary<string, (List<MasterRecord>? Records, string Problem)> _masters =
        new(StringComparer.OrdinalIgnoreCase);

    /// <param name="fetchMaster">Downloads /master/{exchange}; the argument is the exchange code, e.g. "NF".</param>
    public ScripCodeLookup(Func<string, Task<ApiResult>> fetchMaster) => _fetchMaster = fetchMaster;

    /// <summary>
    /// Scrip code for a trading symbol on an exchange. For options and futures pass the expiry (and for options the
    /// strike and "CE"/"PE") so the one contract can be picked out.
    /// </summary>
    /// <returns>The code, or null plus the reason it couldn't be found.</returns>
    public async Task<(string? Code, string Problem)> GetScripCodeAsync(
        string tradingSymbol, string exchange, string? optionType = null, decimal? strike = null, DateTime? expiry = null)
    {
        string symbol = tradingSymbol.Trim();
        if (symbol.Length == 0)
        {
            return (null, "there is no trading symbol to look the scrip code up with.");
        }

        (List<MasterRecord>? records, string problem) = await LoadMasterAsync(exchange);
        if (records is null)
        {
            return (null, problem);
        }

        List<MasterRecord> bySymbol = records
            .Where(r => r.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (bySymbol.Count == 0)
        {
            return (null, $"'{symbol}' is not in the {exchange} scrip master.");
        }

        bool isOption = optionType is "CE" or "PE";

        // A detail narrows the match only when both the position and the master record carry it.
        List<string> codes = bySymbol
            .Where(r => isOption ? r.OptionType is null || r.OptionType == optionType
                                 : r.OptionType is not "CE" and not "PE")
            .Where(r => strike is null || r.Strike is null || r.Strike == strike)
            .Where(r => expiry is null || r.Expiry is null || r.Expiry.Value.Date == expiry.Value.Date)
            .Select(r => r.Code)
            .Distinct()
            .ToList();

        return codes.Count switch
        {
            1 => (codes[0], ""),
            0 => (null, $"'{symbol}' is in the {exchange} scrip master, but no contract matches " +
                        $"{DescribeContract(optionType, strike, expiry)}."),
            _ => (null, $"{codes.Count} contracts in the {exchange} scrip master share the symbol '{symbol}' and the " +
                        "position doesn't say which one (expiry / strike / CE-PE missing).")
        };
    }

    /// <summary>Reads an expiry written in any of the formats Sharekhan is known to use.</summary>
    internal static bool TryParseExpiry(string? text, out DateTime date)
    {
        date = default;
        return text is not null &&
               DateTime.TryParseExact(text.Trim(), ExpiryFormats, CultureInfo.InvariantCulture,
                   DateTimeStyles.AllowWhiteSpaces, out date);
    }

    private async Task<(List<MasterRecord>? Records, string Problem)> LoadMasterAsync(string exchange)
    {
        if (_masters.TryGetValue(exchange, out var cached))
        {
            return cached;
        }

        (List<MasterRecord>? Records, string Problem) result;
        try
        {
            Console.WriteLine($"  Downloading the {exchange} scrip master (once) to look up missing scrip codes...");
            ApiResult response = await _fetchMaster(exchange);
            result = response.IsSuccess
                ? (ParseMaster(response.Body), "")
                : (null, $"the {exchange} scrip master request failed (HTTP {response.StatusCode}): " +
                         Shorten(response.Body));
        }
        catch (FormatException ex)
        {
            result = (null, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            result = (null, $"the {exchange} scrip master couldn't be downloaded: {ex.Message}");
        }
        catch (TaskCanceledException)
        {
            result = (null, $"the {exchange} scrip master download timed out.");
        }

        _masters[exchange] = result; // failures are remembered too, so one bad download isn't repeated per position
        return result;
    }

    private static List<MasterRecord> ParseMaster(string body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new FormatException("the scrip master response is not valid JSON.", ex);
        }

        using (document)
        {
            JsonElement records = FindRecords(document.RootElement) ??
                throw new FormatException("the scrip master response did not contain a list of instruments.");

            var list = new List<MasterRecord>();
            string firstFields = "";

            foreach (JsonElement record in records.EnumerateArray())
            {
                if (record.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (firstFields.Length == 0)
                {
                    firstFields = string.Join(", ", record.EnumerateObject().Select(p => p.Name));
                }

                string? symbol = PositionReader.Pick(record, SymbolFields);
                string? code = PositionReader.Pick(record, CodeFields);
                if (symbol is null || code is null)
                {
                    continue;
                }

                string? expiryText = PositionReader.Pick(record, ExpiryFields);
                decimal? strike = PositionReader.PickNumber(record, StrikeFields);
                string? option = PositionReader.Pick(record, OptionFields)?.ToUpperInvariant();

                list.Add(new MasterRecord(
                    symbol,
                    PositionReader.NormalizeCode(code),
                    TryParseExpiry(expiryText, out DateTime expiry) ? expiry : null,
                    strike is > 0 ? strike : null,
                    option));
            }

            if (list.Count == 0)
            {
                throw new FormatException(
                    "couldn't find a trading symbol and a scrip code in the scrip master records " +
                    $"(fields returned: {firstFields}).");
            }

            return list;
        }
    }

    /// <summary>The shallowest non-empty array of objects: the root itself, "data", or anywhere nested.</summary>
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

    private static string DescribeContract(string? optionType, decimal? strike, DateTime? expiry)
    {
        var parts = new List<string>();
        if (strike is not null)
        {
            parts.Add(strike.Value.ToString("0.##", CultureInfo.InvariantCulture));
        }

        if (optionType is not null)
        {
            parts.Add(optionType);
        }

        if (expiry is not null)
        {
            parts.Add(expiry.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
        }

        return parts.Count == 0 ? "that symbol" : string.Join(" ", parts);
    }

    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200] + "...";

    private sealed record MasterRecord(string Symbol, string Code, DateTime? Expiry, decimal? Strike, string? OptionType);
}
