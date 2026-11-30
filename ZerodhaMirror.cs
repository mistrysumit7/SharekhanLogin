using System.Globalization;
using System.Net;
using KiteConnect;

namespace SharekhanLogin;

/// <summary>
/// Repeats every Sharekhan option buy/sell in a Zerodha account through Kite Connect.
///
/// Symbols differ between brokers, so a Sharekhan contract is matched to its Zerodha twin by underlying, CE/PE,
/// strike and expiry using Zerodha's NFO instruments list (https://kite.trade/docs/connect/v3/market-quotes/#instruments),
/// which is downloaded once at start-up so no lookup is needed when an order is due.
///
/// Safety rules:
///   * A SELL is only sent for a position this run bought on Zerodha, and only for the quantity actually held, so a
///     mirror can never open a short option position by itself.
///   * On exit, any unfilled part of the mirrored buy order is cancelled first.
///   * A Zerodha failure is reported loudly but never changes the Sharekhan strategy result.
/// </summary>
internal sealed class ZerodhaMirror
{
    private const string NfoExchange = "NFO";
    private const string OrderTag = "SKMIRROR";

    private readonly Kite _kite;
    private readonly ZerodhaSettings _settings;
    private readonly string _underlying;
    private readonly int _lots;
    private readonly bool _dryRun;
    private readonly Dictionary<string, Instrument> _index;

    // What this run has bought on Zerodha and not yet sold.
    private string? _openSymbol;
    private string? _buyOrderId;
    private int _boughtQuantity;

    private ZerodhaMirror(
        Kite kite, ZerodhaSettings settings, string underlying, int lots, bool dryRun,
        Dictionary<string, Instrument> index)
    {
        _kite = kite;
        _settings = settings;
        _underlying = underlying;
        _lots = lots;
        _dryRun = dryRun;
        _index = index;
    }

    public string Describe() =>
        $"Zerodha {(_dryRun ? "DRY RUN" : "LIVE")} - {_lots} lot(s), {_settings.OrderType} {_settings.Product}";

    /// <summary>
    /// Signs in (reusing the configured access token if it still works), downloads the NFO instruments and returns
    /// the mirror, or null (after printing why) if anything fails.
    /// </summary>
    public static async Task<ZerodhaMirror?> CreateAsync(SharekhanOptions options)
    {
        ZerodhaSettings z = options.Zerodha;

        try
        {
            var kite = new Kite(z.ApiKey);
            bool signedIn = false;

            if (!string.IsNullOrWhiteSpace(z.AccessToken))
            {
                kite.SetAccessToken(z.AccessToken);
                signedIn = await IsSessionValidAsync(kite);
                if (!signedIn)
                {
                    Console.WriteLine("Zerodha: the configured access token has expired; signing in again.");
                }
            }

            if (!signedIn)
            {
                if (string.IsNullOrWhiteSpace(z.ApiSecret))
                {
                    Console.Error.WriteLine("Zerodha: the access token is missing or expired and no ApiSecret is set to sign in again.");
                    return null;
                }

                string? token = await LoginAsync(kite, z, options.CallbackTimeoutSeconds);
                if (token is null)
                {
                    return null;
                }

                kite.SetAccessToken(token);
            }

            Console.WriteLine("Zerodha: downloading the NFO instruments list...");
            List<Instrument> all = await Task.Run(() => kite.GetInstruments(NfoExchange));

            string underlying = options.Strategy.Underlying;
            Dictionary<string, Instrument> index = BuildIndex(all, underlying);
            if (index.Count == 0)
            {
                Console.Error.WriteLine($"Zerodha: no {underlying} option contracts found in the NFO instruments list.");
                return null;
            }

            Console.WriteLine($"Zerodha: {index.Count} {underlying} option contracts loaded.");

            int lots = z.Lots ?? options.Strategy.Lots;
            bool dryRun = options.Strategy.DryRun || z.DryRun;
            return new ZerodhaMirror(kite, z, underlying, lots, dryRun, index);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Zerodha setup failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Mirrors one Sharekhan order. <paramref name="limitPrice"/> is the same price the Sharekhan order was sent at.
    /// Never throws: a problem is printed instead.
    /// </summary>
    public async Task MirrorAsync(bool buy, OptionContract contract, decimal limitPrice)
    {
        try
        {
            if (buy)
            {
                await BuyAsync(contract, limitPrice);
            }
            else
            {
                await SellAsync(limitPrice);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ZERODHA {(buy ? "BUY" : "SELL")} FAILED for {contract.TradingSymbol}: {ex.Message}");
            if (!buy)
            {
                Console.Error.WriteLine("Check your Zerodha positions and square off manually NOW if needed.");
            }
        }
    }

    private async Task BuyAsync(OptionContract contract, decimal limitPrice)
    {
        if (_openSymbol is not null)
        {
            Console.Error.WriteLine($"Zerodha: already holding {_openSymbol} from this run; skipping a second buy.");
            return;
        }

        Instrument? instrument = Find(contract);
        if (instrument is null)
        {
            Console.Error.WriteLine(
                $"ZERODHA BUY SKIPPED: no Zerodha instrument matches {contract.TradingSymbol} " +
                $"({_underlying} {contract.Type} {contract.Strike} expiring {contract.Expiry:dd-MMM-yyyy}).");
            return;
        }

        string symbol = instrument.Value.TradingSymbol;
        int quantity = _lots * Convert.ToInt32(instrument.Value.LotSize);

        Console.WriteLine($"Zerodha: BUY {symbol} x {quantity} ({_lots} lot(s), {PriceText(limitPrice)}).");

        if (_dryRun)
        {
            Console.WriteLine("[DRY RUN] Zerodha order not sent.");
        }
        else
        {
            _buyOrderId = await PlaceAsync(symbol, Constants.TRANSACTION_TYPE_BUY, quantity, limitPrice);
            Console.WriteLine($"Zerodha: buy order accepted (order id {_buyOrderId}).");
        }

        _openSymbol = symbol;
        _boughtQuantity = quantity;
    }

    private async Task SellAsync(decimal limitPrice)
    {
        if (_openSymbol is null)
        {
            Console.Error.WriteLine(
                "Zerodha: nothing to sell, because this run has no mirrored Zerodha buy. " +
                "Skipping so that no short position is opened by accident.");
            return;
        }

        string symbol = _openSymbol;

        if (_dryRun)
        {
            Console.WriteLine($"[DRY RUN] Zerodha would SELL {symbol} x {_boughtQuantity} ({PriceText(limitPrice)}).");
            ClearPosition();
            return;
        }

        // If the buy limit order is still resting, stop it from filling after we have decided to exit.
        // "Already complete" is the normal case, so an error here is expected and ignored.
        if (_buyOrderId is not null)
        {
            string buyOrderId = _buyOrderId;
            try
            {
                await Task.Run(() => _kite.CancelOrder(buyOrderId));
                Console.WriteLine("Zerodha: cancelled the unfilled part of the buy order.");
            }
            catch (Exception)
            {
                // Already filled (or rejected); nothing to cancel.
            }
        }

        var positions = await Task.Run(() => _kite.GetPositions());
        int held = positions.Net
            .Where(p => p.TradingSymbol == symbol &&
                        p.Exchange == NfoExchange &&
                        string.Equals(p.Product, _settings.Product, StringComparison.OrdinalIgnoreCase))
            .Sum(p => Convert.ToInt32(p.Quantity));

        int quantity = Math.Min(held, _boughtQuantity);
        if (quantity <= 0)
        {
            Console.WriteLine($"Zerodha: no open quantity in {symbol} (the buy was not filled), so there is nothing to sell.");
            ClearPosition();
            return;
        }

        Console.WriteLine($"Zerodha: SELL {symbol} x {quantity} ({PriceText(limitPrice)}).");
        string orderId = await PlaceAsync(symbol, Constants.TRANSACTION_TYPE_SELL, quantity, limitPrice);
        Console.WriteLine($"Zerodha: sell order accepted (order id {orderId}).");
        ClearPosition();
    }

    private async Task<string> PlaceAsync(string symbol, string transactionType, int quantity, decimal limitPrice)
    {
        decimal? price = _settings.OrderType == "MARKET" ? null : limitPrice;

        dynamic response = await Task.Run<object>(() => _kite.PlaceOrder(
            Exchange: NfoExchange,
            TradingSymbol: symbol,
            TransactionType: transactionType,
            Quantity: quantity,
            Price: price,
            Product: _settings.Product,
            OrderType: _settings.OrderType,
            Validity: Constants.VALIDITY_DAY,
            Variety: Constants.VARIETY_REGULAR,
            Tag: OrderTag));

        return (string)response["data"]["order_id"];
    }

    private string PriceText(decimal limitPrice) =>
        _settings.OrderType == "MARKET" ? "MARKET" : $"LIMIT {limitPrice.ToString("0.00", CultureInfo.InvariantCulture)}";

    private void ClearPosition()
    {
        _openSymbol = null;
        _buyOrderId = null;
        _boughtQuantity = 0;
    }

    private Instrument? Find(OptionContract contract) =>
        _index.GetValueOrDefault(Key(_underlying, contract.Type, contract.Strike, contract.Expiry));

    private static Dictionary<string, Instrument> BuildIndex(List<Instrument> all, string underlying)
    {
        var index = new Dictionary<string, Instrument>();

        foreach (Instrument instrument in all)
        {
            if (!string.Equals(instrument.Name, underlying, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string type = instrument.InstrumentType ?? "";
            if (type != "CE" && type != "PE")
            {
                continue;
            }

            DateTime? expiry = instrument.Expiry;
            if (expiry is null)
            {
                continue;
            }

            index.TryAdd(Key(underlying, type, Convert.ToDecimal(instrument.Strike), expiry.Value), instrument);
        }

        return index;
    }

    private static string Key(string underlying, string type, decimal strike, DateTime expiry) =>
        $"{underlying.ToUpperInvariant()}|{type.ToUpperInvariant()}|" +
        $"{strike.ToString("0.##", CultureInfo.InvariantCulture)}|{expiry:yyyy-MM-dd}";

    private static async Task<bool> IsSessionValidAsync(Kite kite)
    {
        try
        {
            await Task.Run(() => kite.GetProfile());
            return true;
        }
        catch (TokenException)
        {
            return false;
        }
    }

    /// <summary>Browser login: captures the request_token from the local redirect (or a manual paste) and exchanges it.</summary>
    private static async Task<string?> LoginAsync(Kite kite, ZerodhaSettings z, int timeoutSeconds)
    {
        LoginCallbackListener? callback = null;
        if (LoginCallbackListener.TryCreate(z.RedirectUri, out LoginCallbackListener? created, out string reason))
        {
            try
            {
                created.Start();
                callback = created;
            }
            catch (HttpListenerException ex)
            {
                Console.WriteLine($"Couldn't listen on {created.Prefix} ({ex.Message}). Falling back to manual paste.");
            }
        }
        else
        {
            Console.WriteLine($"Automatic capture is off: {reason}");
        }

        string loginUrl = kite.GetLoginURL();
        Console.WriteLine();
        Console.WriteLine("Zerodha - sign in to Kite in your browser:");
        Console.WriteLine(loginUrl);
        ConsoleHelpers.TryOpenBrowser(loginUrl);

        string? input = null;
        if (callback != null)
        {
            Console.WriteLine(
                $"Waiting up to {timeoutSeconds}s for the redirect to {z.RedirectUri} " +
                "(press Enter to paste the token manually instead)...");

            ConsoleHelpers.EnterPressed(); // drop any stray key presses typed earlier
            try
            {
                input = await callback.WaitForRequestTokenAsync(
                    TimeSpan.FromSeconds(timeoutSeconds), ConsoleHelpers.EnterPressed);
            }
            finally
            {
                callback.Stop();
            }
        }

        if (input == null)
        {
            Console.WriteLine("Paste the full redirected URL (or just the request_token) and press Enter:");
            Console.Write("> ");
            input = Console.ReadLine();
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.Error.WriteLine("Zerodha: no request token provided.");
            return null;
        }

        string requestToken = Uri.UnescapeDataString(RequestTokenParser.Extract(input));
        User user = await Task.Run(() => kite.GenerateSession(requestToken, z.ApiSecret));
        Console.WriteLine("Zerodha: signed in.");
        return user.AccessToken;
    }
}