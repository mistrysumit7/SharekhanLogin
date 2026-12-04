using System.Text.Encodings.Web;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Builds and sends buy/sell orders for an option contract. In DryRun mode (the default) the payload is only printed.
/// The field names follow Sharekhan's cash-order sample plus the derivative fields; confirm them against the
/// current order documentation before turning DryRun off.
/// Every order Sharekhan accepts is repeated by each <see cref="IOrderMirror"/> (Zerodha, Shoonya, Motilal), all at once.
/// When short selling, the opening order is a SELL and the closing orders are BUYs; the lot arithmetic is the same.
/// With PlaceSharekhanOrders = false nothing is sent to Sharekhan and the mirrors' orders are the only ones.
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
    private readonly IReadOnlyList<IOrderMirror> _mirrors;
    private int _lotsClosed; // lots already closed at the target (trailing stop mode), so the final closing order only closes the rest

    public OrderPlacer(
        SharekhanApiClient api, StrategySettings settings, string customerId, IReadOnlyList<IOrderMirror>? mirrors = null)
    {
        _api = api;
        _settings = settings;
        _customerId = customerId;
        _mirrors = mirrors ?? Array.Empty<IOrderMirror>();
    }

    /// <summary>
    /// Returns true if the order was accepted (or, in dry-run, would have been sent). <paramref name="buy"/> is the side of
    /// the order and <paramref name="opening"/> says whether it opens the position (a buy normally, a sell when short selling)
    /// or closes it. <paramref name="part"/> only matters for a closing order: Target closes the target lots only, All closes
    /// everything not yet closed.
    /// </summary>
    public async Task<bool> PlaceAsync(bool buy, bool opening, OptionContract contract, decimal ltp, ExitPart part = ExitPart.All)
    {
        bool placed = await PlaceCoreAsync(buy, opening, contract, ltp, part);
        if (placed && !opening && part == ExitPart.Target)
        {
            _lotsClosed = _settings.TargetLots;
        }

        return placed;
    }

    private async Task<bool> PlaceCoreAsync(bool buy, bool opening, OptionContract contract, decimal ltp, ExitPart part)
    {
        if (!_settings.PlaceSharekhanOrders)
        {
            // Mirrors only: their orders are the strategy's orders. It counts as placed if at least one of them placed it
            // (each mirror reports its own failure), so one broker being down does not stop the other.
            if (_mirrors.Count == 0)
            {
                Console.Error.WriteLine("PlaceSharekhanOrders is false but there is no mirror (Zerodha / Shoonya), so no order was sent.");
                return false;
            }

            Console.WriteLine($"Sharekhan order skipped (PlaceSharekhanOrders is false): {(buy ? "BUY" : "SELL")} {contract.TradingSymbol}.");
            return await MirrorAllAsync(buy, opening, contract, LimitPrice(buy, ltp), part);
        }

        int lots = opening ? _settings.Lots
            : part == ExitPart.Target ? _settings.TargetLots
            : _settings.Lots - _lotsClosed;
        Dictionary<string, object> body = Build(buy, contract, ltp, lots * _settings.LotSize);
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

        // Mirror only what Sharekhan accepted, so the other accounts never get a trade Sharekhan did not take. The
        // mirrors report their own failures and never throw, so they cannot change the result returned to the strategy.
        if (accepted && _mirrors.Count > 0)
        {
            await MirrorAllAsync(buy, opening, contract, LimitPrice(buy, ltp), part);
        }

        return accepted;
    }

    /// <summary>Sends the order to every mirror at the same time. True if at least one of them placed it.</summary>
    private async Task<bool> MirrorAllAsync(bool buy, bool opening, OptionContract contract, decimal limitPrice, ExitPart part)
    {
        bool[] results = await Task.WhenAll(_mirrors.Select(m => m.MirrorAsync(buy, opening, contract, limitPrice, part)));
        return results.Any(placed => placed);
    }

    /// <summary>Marketable limit price: through the market by LimitBuffer, on the 0.05 tick grid.</summary>
    private decimal LimitPrice(bool buy, decimal ltp)
    {
        decimal raw = buy ? ltp + _settings.LimitBuffer : ltp - _settings.LimitBuffer;
        return Math.Max(0.05m, Math.Round(raw / 0.05m) * 0.05m);
    }

    private Dictionary<string, object> Build(bool buy, OptionContract contract, decimal ltp, int quantity)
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
            ["quantity"] = quantity,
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
