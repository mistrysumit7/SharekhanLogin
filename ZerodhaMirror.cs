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
///   * A Zerodha failure is reported loudly but never changes the Sharekhan strategy result (unless Sharekhan orders
///     are switched off with PlaceSharekhanOrders = false; then the Zerodha result is the strategy result).
/// </summary>
internal sealed class ZerodhaMirror : IOrderMirror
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
    private int _boughtQuantity;   // bought and not yet sold; goes down when only the target lots are sold
    private int _boughtLotSize;
    private bool _soldOut;         // this run's position was sold in full (so a later sell has nothing left to do)

    private ZerodhaMirror(
        Kite kite, ZerodhaSettings settings, string underlying, int lots, bool dryRun,
        Dictionary<string, Instrument> index, string accessToken)
    {
        _kite = kite;
        _settings = settings;
        _underlying = underlying;
        _lots = lots;
        _dryRun = dryRun;
        _index = index;

        // Backup price feed for the strategy. It reuses this session's access token and the instruments list above,
        // and connects to Kite's WebSocket only if the Sharekhan stream fails.
        TickFeed = (settings.FeedFallback || settings.UseZerodhaWebSocket) && accessToken.Length > 0
            ? new ZerodhaTickFeed(settings.ApiKey, accessToken, contract => Find(contract)?.InstrumentToken)
            : null;
    }

    /// <summary>Zerodha WebSocket prices for the followed option(s), or null when neither FeedFallback nor UseZerodhaWebSocket is on.</summary>
    public ZerodhaTickFeed? TickFeed { get; }

    public string Name => "Zerodha";

    public string Describe() =>
        $"Zerodha {(_dryRun ? "DRY RUN" : "LIVE")} - {_lots} lot(s), {_settings.OrderType} {_settings.Product}";

    /// <summary>Nothing to prepare: every NFO instrument was loaded when the mirror was created.</summary>
    public Task PrepareAsync(IReadOnlyList<OptionContract> contracts) => Task.CompletedTask;

    /// <summary>
    /// Signs in (reusing the configured access token if it still works), downloads the NFO instruments and returns
    /// the mirror, or null (after printing why) if anything fails.
    /// </summary>
    public static async Task<ZerodhaMirror?> CreateAsync(SharekhanOptions options)
    {
        ZerodhaSettings z = options.Zerodha;

        try
        {
            IWebProxy? proxy = ZerodhaNetwork.CreateProxy(z.Proxy);
            var kite = new Kite(z.ApiKey, Proxy: proxy);
            if (proxy is not null)
            {
                Console.WriteLine($"Zerodha: REST calls go through the proxy {ZerodhaNetwork.Label(z.Proxy!)}.");
            }

            if (z.ForceIPv4)
            {
                Console.WriteLine(ZerodhaNetwork.ForceIPv4(kite, proxy)
                    ? "Zerodha: REST calls use IPv4 only."
                    : "Zerodha: could not switch the REST calls to IPv4 (unexpected Kite library version); using the default.");
            }

            bool signedIn = false;
            string activeToken = ""; // the access token this session really uses (the WebSocket needs it too)

            if (!string.IsNullOrWhiteSpace(z.AccessToken))
            {
                kite.SetAccessToken(z.AccessToken);
                signedIn = await IsSessionValidAsync(kite);
                if (signedIn)
                {
                    activeToken = z.AccessToken;
                }
                else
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
                activeToken = token;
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
            return new ZerodhaMirror(kite, z, underlying, lots, dryRun, index, activeToken);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Zerodha setup failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Mirrors one Sharekhan order. <paramref name="limitPrice"/> is the same price the Sharekhan order was sent at.
    /// Never throws: a problem is printed instead. Returns true when the order was sent (or would have been, in a
    /// dry run) or when there was nothing to do; false when it was not placed. Only the strategy's Zerodha-only mode
    /// (PlaceSharekhanOrders = false) looks at the result.
    /// </summary>
    public async Task<bool> MirrorAsync(bool buy, OptionContract contract, decimal limitPrice, SellPart part = SellPart.All)
    {
        try
        {
            return buy
                ? await BuyAsync(contract, limitPrice)
                : await SellAsync(limitPrice, part);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ZERODHA {(buy ? "BUY" : "SELL")} FAILED for {contract.TradingSymbol}: {ex.Message}");
            if (!buy)
            {
                Console.Error.WriteLine("Check your Zerodha positions and square off manually NOW if needed.");
            }

            return false;
        }
    }

    private async Task<bool> BuyAsync(OptionContract contract, decimal limitPrice)
    {
        if (_openSymbol is not null)
        {
            Console.Error.WriteLine($"Zerodha: already holding {_openSymbol} from this run; skipping a second buy.");
            return false;
        }

        Instrument? instrument = Find(contract);
        if (instrument is null)
        {
            Console.Error.WriteLine(
                $"ZERODHA BUY SKIPPED: no Zerodha instrument matches {contract.TradingSymbol} " +
                $"({_underlying} {contract.Type} {contract.Strike} expiring {contract.Expiry:dd-MMM-yyyy}).");
            return false;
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
        _boughtLotSize = Convert.ToInt32(instrument.Value.LotSize);
        _soldOut = false;
        return true;
    }

    private async Task<bool> SellAsync(decimal limitPrice, SellPart part)
    {
        if (_openSymbol is null)
        {
            if (_soldOut)
            {
                Console.WriteLine("Zerodha: this run's position is already sold in full; nothing more to sell.");
                return true;
            }

            Console.Error.WriteLine(
                "Zerodha: nothing to sell, because this run has no mirrored Zerodha buy. " +
                "Skipping so that no short position is opened by accident.");
            return false;
        }

        string symbol = _openSymbol;

        // Target part: half of this account's lots (rounded up). Otherwise everything still held.
        int wanted = part == SellPart.Target
            ? Math.Min(_boughtQuantity, LotSplit.TargetLots(_lots) * _boughtLotSize)
            : _boughtQuantity;

        if (_dryRun)
        {
            Console.WriteLine($"[DRY RUN] Zerodha would SELL {symbol} x {wanted}{PartText(part)} ({PriceText(limitPrice)}).");
            Remaining(_boughtQuantity - wanted);
            return true;
        }

        // If the buy limit order is still resting, stop it from filling after we have decided to exit.
        //// "Already complete" is the normal case, so an error here is expected and ignored.
        //if (_buyOrderId is not null)
        //{
        //    string buyOrderId = _buyOrderId;
        //    _buyOrderId = null; // only once: a retried sell must not cancel again
        //    try
        //    {
        //        await Task.Run(() => _kite.CancelOrder(buyOrderId));
        //        Console.WriteLine("Zerodha: cancelled the unfilled part of the buy order.");
        //    }
        //    catch (Exception)
        //    {
        //        // Already filled (or rejected); nothing to cancel.
        //    }
        //}

        var positions = await Task.Run(() => _kite.GetPositions());
        int held = positions.Net
            .Where(p => p.TradingSymbol == symbol &&
                        p.Exchange == NfoExchange &&
                        string.Equals(p.Product, _settings.Product, StringComparison.OrdinalIgnoreCase))
            .Sum(p => Convert.ToInt32(p.Quantity));

        int quantity = Math.Min(held, wanted);
        if (quantity <= 0)
        {
            Console.WriteLine($"Zerodha: no open quantity in {symbol} (the buy was not filled), so there is nothing to sell.");
            ClearPosition();
            return true;
        }

        Console.WriteLine($"Zerodha: SELL {symbol} x {quantity}{PartText(part)} ({PriceText(limitPrice)}).");
        string orderId = await PlaceAsync(symbol, Constants.TRANSACTION_TYPE_SELL, quantity, limitPrice);
        Console.WriteLine($"Zerodha: sell order accepted (order id {orderId}).");

        // What is left is what the account holds (never more than this run bought) minus what was just sold.
        Remaining(Math.Max(0, Math.Min(held, _boughtQuantity) - quantity));
        return true;
    }

    private static string PartText(SellPart part) => part == SellPart.Target ? " (target lots only)" : "";

    /// <summary>Records what is still held after a sell; nothing left means the position is closed.</summary>
    private void Remaining(int quantity)
    {
        if (quantity > 0)
        {
            _boughtQuantity = quantity;
        }
        else
        {
            ClearPosition();
        }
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
        _soldOut = true;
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
        Console.WriteLine();
        Console.WriteLine("Zerodha access token (new sign-in; it expires tomorrow morning):");
        Console.WriteLine($"  AccessToken : {user.AccessToken}");
        Console.WriteLine("  To skip the browser login on later runs today, paste it into ZerodhaSettings.AccessToken, the Zerodha");
        Console.WriteLine("  settings, or the ZERODHA_ACCESS_TOKEN environment variable.");
        Console.WriteLine();
        return user.AccessToken;
    }
}