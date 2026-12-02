using System.Text.Encodings.Web;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Builds and sends buy/sell orders for an option contract. In DryRun mode (the default) the payload is only printed.
/// The field names follow Sharekhan's cash-order sample plus the derivative fields; confirm them against the
/// current order documentation before turning DryRun off.
/// When a <see cref="ZerodhaMirror"/> is supplied, every order Sharekhan accepts is repeated in the Zerodha account.
/// With PlaceSharekhanOrders = false nothing is sent to Sharekhan and the Zerodha order is the only one.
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
    private readonly ZerodhaMirror? _mirror;

    public OrderPlacer(SharekhanApiClient api, StrategySettings settings, string customerId, ZerodhaMirror? mirror = null)
    {
        _api = api;
        _settings = settings;
        _customerId = customerId;
        _mirror = mirror;
    }

    /// <summary>Returns true if the order was accepted (or, in dry-run, would have been sent).</summary>
    public async Task<bool> PlaceAsync(bool buy, OptionContract contract, decimal ltp)
    {
        if (!_settings.PlaceSharekhanOrders)
        {
            // Zerodha only: its order is the strategy's order, so its result is the result.
            if (_mirror is null)
            {
                Console.Error.WriteLine("PlaceSharekhanOrders is false but there is no Zerodha mirror, so no order was sent.");
                return false;
            }

            Console.WriteLine($"Sharekhan order skipped (PlaceSharekhanOrders is false): {(buy ? "BUY" : "SELL")} {contract.TradingSymbol}.");
            return await _mirror.MirrorAsync(buy, contract, LimitPrice(buy, ltp));
        }

        Dictionary<string, object> body = Build(buy, contract, ltp);
        bool accepted;

        if (_settings.DryRun)
        {
            Console.WriteLine($"[DRY RUN] would send {(buy ? "BUY" : "SELL")} order:");
            Console.WriteLine(JsonSerializer.Serialize(body, Pretty));
            accepted = true;
        }
        else
        {
            try
            {
                ApiResult result = await _api.PlaceOrderAsync(body);
                Console.WriteLine($"Order response (HTTP {result.StatusCode}):");
                Console.WriteLine(ConsoleHelpers.PrettyJson(result.Body));
                accepted = result.IsSuccess && !ReportsError(result.Body);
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

        // Mirror only what Sharekhan accepted, so Zerodha never gets a trade Sharekhan did not take. The mirror
        // reports its own failures and never throws, so it cannot change the result returned to the strategy.
        if (accepted && _mirror is not null)
        {
            await _mirror.MirrorAsync(buy, contract, LimitPrice(buy, ltp));
        }

        return accepted;
    }

    /// <summary>Marketable limit price: through the market by LimitBuffer, on the 0.05 tick grid.</summary>
    private decimal LimitPrice(bool buy, decimal ltp)
    {
        decimal raw = buy ? ltp + _settings.LimitBuffer : ltp - _settings.LimitBuffer;
        return Math.Max(0.05m, Math.Round(raw / 0.05m) * 0.05m);
    }

    private Dictionary<string, object> Build(bool buy, OptionContract contract, decimal ltp)
    {
        decimal price = LimitPrice(buy, ltp);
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
    private static bool ReportsError(string body)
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