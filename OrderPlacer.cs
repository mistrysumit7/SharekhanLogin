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
///
/// Safety rule: a closing order (a SELL of a bought position, a BUY-back of a short one) is only sent after Sharekhan's
/// positions show the matching open position (long for a SELL, short for a BUY-back), and only for the quantity held. If there
/// is none, or the positions cannot be read, nothing is sent to Sharekhan, so a sudden price move can never open a position in
/// the opposite direction by accident. The mirrors apply the same rule to their own accounts.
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
    private bool _closedOnSharekhan;  // a closing order was accepted by Sharekhan, so finding nothing left to close is expected
    private bool _targetMirrored;     // the mirrors have been told to close the target lots (this must happen only once)

    private enum CloseCheck { Send, NothingHeld, Unverified, AlreadyClosed }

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
        int quantity = lots * _settings.LotSize;

        // A closing order needs the matching open position (a dry run sends nothing, so there is nothing to verify).
        if (!opening && !_settings.DryRun)
        {
            (CloseCheck check, int allowed) = await CheckBeforeClosingAsync(buy, contract, quantity);
            if (check != CloseCheck.Send)
            {
                // Nothing goes to Sharekhan. The mirrors check their own accounts before they close, so they still close
                // whatever they hold.
                if (_mirrors.Count > 0)
                {
                    await MirrorClosingAsync(buy, contract, ltp, part);
                }

                return check == CloseCheck.AlreadyClosed;
            }

            quantity = allowed;
        }

        Dictionary<string, object> body = Build(buy, contract, ltp, quantity);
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
        if (accepted && !opening)
        {
            _closedOnSharekhan = true;
        }

        if (accepted && _mirrors.Count > 0)
        {
            if (opening)
            {
                await MirrorAllAsync(buy, true, contract, LimitPrice(buy, ltp), part);
            }
            else
            {
                await MirrorClosingAsync(buy, contract, ltp, part);
            }
        }

        return accepted;
    }

    /// <summary>
    /// Tells the mirrors to close. The target lots must reach them only once even if the strategy retries the target exit
    /// (for instance because Sharekhan had nothing to close at first), or a retry would sell more than the target lots there.
    /// </summary>
    private async Task MirrorClosingAsync(bool buy, OptionContract contract, decimal ltp, ExitPart part)
    {
        if (part == ExitPart.Target)
        {
            if (_targetMirrored)
            {
                return;
            }

            _targetMirrored = true;
        }

        await MirrorAllAsync(buy, false, contract, LimitPrice(buy, ltp), part);
    }

    /// <summary>
    /// The safety check for a closing order. <paramref name="buy"/> is the side of the closing order: a BUY closes a short
    /// position, a SELL closes a bought one. Returns Send with the quantity to close (what is held, at most
    /// <paramref name="wanted"/>), or the reason nothing should be sent.
    /// </summary>
    private async Task<(CloseCheck Check, int Quantity)> CheckBeforeClosingAsync(bool buy, OptionContract contract, int wanted)
    {
        string verb = buy ? "BUY" : "SELL";
        string kind = buy ? "short" : "long";
        string name = contract.TradingSymbol;

        SharekhanNet net = await ReadNetAsync(contract);
        if (!net.Readable)
        {
            Console.Error.WriteLine(
                $"SHAREKHAN {verb} NOT SENT: could not verify the open {kind} position in {name} ({net.Detail}). " +
                "Check your Sharekhan positions and square off manually NOW if needed.");
            return (CloseCheck.Unverified, 0);
        }

        decimal units = _settings.SharekhanPositionInLots ? net.NetUnits * _settings.LotSize : net.NetUnits;
        decimal held = buy ? -units : units; // a short position shows as a negative net quantity
        if (held <= 0)
        {
            if (_closedOnSharekhan)
            {
                Console.WriteLine($"Sharekhan: this run's position is already {(buy ? "bought back" : "sold")} in full; nothing more to {(buy ? "buy back" : "sell")}.");
                return (CloseCheck.AlreadyClosed, 0);
            }

            Console.Error.WriteLine(
                $"SHAREKHAN {verb} NOT SENT: no open {kind} position in {name} (net {units:0.##}; {net.Detail}), so there is nothing to " +
                $"{(buy ? "buy back" : "sell")} and sending it would open a {(buy ? "long" : "short")} position by accident. " +
                "If the entry order is still unfilled, cancel it in your Sharekhan order book.");
            return (CloseCheck.NothingHeld, 0);
        }

        int lotSize = _settings.LotSize;
        int heldUnits = (int)(held / lotSize) * lotSize; // whole lots only
        if (heldUnits < lotSize)
        {
            Console.Error.WriteLine(
                $"SHAREKHAN {verb} NOT SENT: the positions show {held:0.##} in {name}, which is less than one lot ({lotSize}). " +
                "If your account reports positions in lots, set SharekhanPositionInLots to true. " +
                "Check your Sharekhan positions and square off manually NOW if needed.");
            return (CloseCheck.Unverified, 0);
        }

        int quantity = Math.Min(heldUnits, wanted);
        Console.WriteLine(
            $"Sharekhan: open {kind} position confirmed in {name}: {heldUnits} held, closing {quantity}" +
            (quantity < wanted ? $" (asked for {wanted})." : "."));
        return (CloseCheck.Send, quantity);
    }

    /// <summary>Reads Sharekhan's positions (retried briefly, since a hiccup must not decide whether an exit is sent).</summary>
    private async Task<SharekhanNet> ReadNetAsync(OptionContract contract)
    {
        string last = "no answer";
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                ApiResult result = await _api.GetPositionsAsync(_customerId);
                if (result.IsSuccess && !ReportsError(result.Body))
                {
                    // A response the parser cannot understand will not get better by asking again.
                    return SharekhanPositions.Net(result.Body, contract, _settings.Underlying);
                }

                string snippet = result.Body.Length > 140 ? result.Body[..140] + "..." : result.Body;
                last = $"HTTP {result.StatusCode}: {snippet.ReplaceLineEndings(" ")}";
            }
            catch (HttpRequestException ex)
            {
                last = ex.Message;
            }
            catch (TaskCanceledException)
            {
                last = "the request timed out";
            }

            if (attempt < 3)
            {
                await Task.Delay(400);
            }
        }

        return new SharekhanNet(false, 0, last);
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