using System.Text.Encodings.Web;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Builds and sends buy/sell orders for an option contract. In DryRun mode (the default) the payload is only printed.
/// The field names follow Sharekhan's cash-order sample plus the derivative fields; confirm them against the
/// current order documentation before turning DryRun off.
/// </summary>
internal sealed class OrderPlacer
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SharekhanApiClient _api;
    private readonly StrategySettings _settings;
    private readonly string _customerId;

    public OrderPlacer(SharekhanApiClient api, StrategySettings settings, string customerId)
    {
        _api = api;
        _settings = settings;
        _customerId = customerId;
    }

    public static async Task<string?> GetScripCodeAsync(
    HttpClient http, string apiKey, string accessToken, string exchange, string tradingSymbol,
    string apiRoot = "https://api.sharekhan.com/skapi/services")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{apiRoot}/master/{Uri.EscapeDataString(exchange)}");
        request.Headers.TryAddWithoutValidation("api-key", apiKey);
        request.Headers.TryAddWithoutValidation("access-token", accessToken);

        using HttpResponseMessage response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        // Your existing ScripMaster class does the parsing and the symbol search.
        List<Scrip> scrips = ScripMaster.Parse(await response.Content.ReadAsStringAsync());
        (List<Scrip> matches, bool exact) = ScripMaster.Search(scrips, tradingSymbol);
        if (!exact || matches.Count == 0)
        {
            return null;                       // symbol not in the master
        }

        if (matches.Count == 1)
        {
            return matches[0].Code;
        }

        // Same symbol under several series: take the plain equity (EQ) one if it is unambiguous.
        List<Scrip> eq = matches.Where(s => string.Equals(s.Series, "EQ", StringComparison.OrdinalIgnoreCase)).ToList();
        return eq.Count == 1 ? eq[0].Code : null;
    }

    /// <summary>Returns true if the order was accepted (or, in dry-run, would have been sent).</summary>
    public async Task<bool> PlaceAsync(bool buy, OptionContract contract, decimal ltp)
    {
        Dictionary<string, object> body = Build(buy, contract, ltp);

        if (_settings.DryRun)
        {
            Console.WriteLine($"[DRY RUN] would send {(buy ? "BUY" : "SELL")} order:");
            Console.WriteLine(JsonSerializer.Serialize(body, Pretty));
            return true;
        }

        try
        {
            ApiResult result = await _api.PlaceOrderAsync(body);
            Console.WriteLine($"Order response (HTTP {result.StatusCode}):");
            Console.WriteLine(ConsoleHelpers.PrettyJson(result.Body));
            return result.IsSuccess && !ReportsError(result.Body);
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Network error while placing the order: {ex.Message}");
            return false;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("Placing the order timed out. Check your order book before doing anything else.");
            return false;
        }
    }

    private Dictionary<string, object> Build(bool buy, OptionContract contract, decimal ltp)
    {
        // Marketable limit price: through the market by LimitBuffer, on the 0.05 tick grid.
        decimal raw = buy ? ltp + _settings.LimitBuffer : ltp - _settings.LimitBuffer;
        decimal price = Math.Max(0.05m, Math.Round(raw / 0.05m) * 0.05m);
        //price = price - 1;
        _ = int.TryParse(contract.Code, out int scripCode);

        var body = new Dictionary<string, object>
        {
            ["customerId"] = _customerId,
            ["scripCode"] = scripCode,
            ["tradingSymbol"] = contract.TradingSymbol,
            ["exchange"] = InstrumentKey.NseFno,
            ["transactionType"] = buy ? "B" : "S",
            ["quantity"] = _settings.Lots * _settings.LotSize,
            ["disclosedQty"] = 0,
            ["price"] = price.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
            ["triggerPrice"] = "0",
            ["rmsCode"] = _settings.RmsCode,
            ["afterHour"] = "N",
            ["orderType"] = "NORMAL",
            ["channelUser"] = _customerId,
            ["validity"] = "GFD",
            ["requestType"] = "NEW",
            ["productType"] = _settings.ProductType,
            ["strikePrice"] = contract.Strike.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
            ["optionType"] = contract.Type,
            ["expiry"] = contract.Expiry.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrWhiteSpace(_settings.InstrumentType))
        {
            body["instrumentType"] = _settings.InstrumentType;
        }

        return body;
    }

    /// <summary>The API can answer HTTP 200 with an error inside the body; look for a failing "status" field.</summary>
    internal static bool ReportsError(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out JsonElement status))
            {
                if (status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out int code))
                {
                    return code >= 400;
                }

                if (status.ValueKind == JsonValueKind.String)
                {
                    string text = status.GetString() ?? "";
                    return text.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                           text.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
                           text.Equals("fail", StringComparison.OrdinalIgnoreCase) ||
                           (int.TryParse(text, out int numeric) && numeric >= 400);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON; rely on the HTTP status.
        }

        return false;
    }
}
