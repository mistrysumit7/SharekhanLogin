//using System.Globalization;
//using SharekhanLogin.Mirroring;

//namespace SharekhanLogin;

///// <summary>
///// A second account that repeats every Sharekhan option buy/sell. ZerodhaMirror and ShoonyaOrderMirror implement it,
///// and MirrorGroup runs several of them side by side, so OrderPlacer and StrategyFlow do not care how many there are.
///// Implementations report their own failures and never throw.
///// </summary>
//internal interface IBrokerMirror
//{
//    string Name { get; }

//    string Describe();

//    /// <summary>
//    /// Called once the CE/PE to watch are known and before any order is due, so a mirror can look up whatever it needs
//    /// (Shoonya confirms the symbol and lot size) without adding delay at the moment of the buy.
//    /// </summary>
//    Task PrepareAsync(IReadOnlyList<OptionContract> contracts) => Task.CompletedTask;

//    /// <summary>Mirrors one Sharekhan order. <paramref name="limitPrice"/> is the price the Sharekhan order was sent at.</summary>
//    Task MirrorAsync(bool buy, OptionContract contract, decimal limitPrice);
//}

///// <summary>Sends each order to every mirror at the same time; one mirror failing or being slow does not hold up the others.</summary>
//internal sealed class MirrorGroup : IBrokerMirror
//{
//    private readonly IReadOnlyList<IBrokerMirror> _mirrors;

//    public MirrorGroup(IEnumerable<IBrokerMirror> mirrors) => _mirrors = mirrors.ToList();

//    public string Name => string.Join("+", _mirrors.Select(m => m.Name));

//    public string Describe() => string.Join("  |  ", _mirrors.Select(m => m.Describe()));

//    public Task PrepareAsync(IReadOnlyList<OptionContract> contracts) =>
//        Task.WhenAll(_mirrors.Select(m => Guard(m, () => m.PrepareAsync(contracts))));

//    public Task MirrorAsync(bool buy, OptionContract contract, decimal limitPrice) =>
//        Task.WhenAll(_mirrors.Select(m => Guard(m, () => m.MirrorAsync(buy, contract, limitPrice))));

//    private static async Task Guard(IBrokerMirror mirror, Func<Task> work)
//    {
//        try
//        {
//            await work();
//        }
//        catch (Exception ex)
//        {
//            Console.Error.WriteLine($"{mirror.Name.ToUpperInvariant()} MIRROR ERROR: {ex.Message}");
//        }
//    }
//}

///// <summary>
///// Repeats every Sharekhan option buy/sell in a Shoonya account (see Shoonya.cs for login and REST calls).
/////
///// The Shoonya contract is found from the Sharekhan one: its symbol is built from underlying, expiry, CE/PE and strike
///// (NIFTY09DEC26C24500) and confirmed, with the lot size, in Shoonya's option chain. That lookup is done in
///// <see cref="PrepareAsync"/> right after the strategy picks its contracts, so the buy itself does not wait for it.
/////
///// Same safety rules as ZerodhaMirror:
/////   * A SELL is only sent for a position this run bought on Shoonya, and only for the quantity actually held, so the
/////     mirror can never open a short option position by itself.
/////   * On exit, any unfilled part of the mirrored buy order is cancelled first.
/////   * A Shoonya failure is reported loudly but never changes the Sharekhan strategy result.
///// </summary>
//internal sealed class ShoonyaOrderMirror : IBrokerMirror
//{
//    private const string Exchange = "NFO";
//    private const string OrderTag = "SKMIRROR";

//    private sealed record Resolved(string Tsym, int LotSize);

//    private readonly ShoonyaConfig _cfg;
//    private readonly ShoonyaClient _client;
//    private readonly ShoonyaMirror _broker;
//    private readonly string _underlying;
//    private readonly int _lots;
//    private readonly int _fallbackLotSize;
//    private readonly bool _dryRun;
//    private readonly ProductKind _product;
//    private readonly Dictionary<string, Resolved> _resolved = new();   // by Sharekhan scrip code

//    // What this run has bought on Shoonya and not yet sold.
//    private string? _openSymbol;
//    private string? _buyOrderNo;
//    private int _boughtQuantity;

//    private ShoonyaOrderMirror(
//        ShoonyaConfig cfg, ShoonyaClient client, string underlying, int lots, int fallbackLotSize, bool dryRun)
//    {
//        _cfg = cfg;
//        _client = client;
//        _broker = new ShoonyaMirror(cfg, client);
//        _underlying = underlying;
//        _lots = lots;
//        _fallbackLotSize = fallbackLotSize;
//        _dryRun = dryRun;
//        _product = cfg.ToProductKind();
//    }

//    public string Name => "Shoonya";

//    public string Describe() =>
//        $"Shoonya {(_dryRun ? "DRY RUN" : "LIVE")} - {_lots} lot(s), LIMIT {_cfg.Product}";

//    /// <summary>
//    /// Signs in (reusing today's saved token if Shoonya still accepts it) and returns the mirror,
//    /// or null (after printing why) if anything fails.
//    /// </summary>
//    public static async Task<ShoonyaOrderMirror?> CreateAsync(SharekhanOptions options, ShoonyaConfig cfg)
//    {
//        string? problem = cfg.Validate();
//        if (problem is not null)
//        {
//            Console.Error.WriteLine($"Shoonya: {problem}");
//            return null;
//        }

//        try
//        {
//            var auth = new ShoonyaAuth(cfg);
//            var client = new ShoonyaClient(cfg);

//            if (!await auth.EnsureLoggedInAsync())
//            {
//                return null;
//            }

//            (SessionCheck state, string detail) = await client.ValidateSessionAsync();

//            if (state == SessionCheck.Expired && auth.UsedCachedToken)
//            {
//                Console.WriteLine("Shoonya: the token saved earlier is no longer accepted; signing in again.");
//                if (!await auth.EnsureLoggedInAsync(forceFresh: true))
//                {
//                    return null;
//                }

//                (state, detail) = await client.ValidateSessionAsync();
//            }

//            switch (state)
//            {
//                case SessionCheck.Expired:
//                    Console.Error.WriteLine($"Shoonya: the session was rejected ({detail}).");
//                    return null;
//                case SessionCheck.Unknown:
//                    Console.WriteLine($"Shoonya: could not confirm the session ({detail}); continuing, the first order will show whether it works.");
//                    break;
//                default:
//                    Console.WriteLine("Shoonya: session is valid.");
//                    break;
//            }

//            int lots = cfg.Lots ?? options.Strategy.Lots;
//            bool dryRun = options.Strategy.DryRun || cfg.DryRun;
//            return new ShoonyaOrderMirror(cfg, client, options.Strategy.Underlying, lots, options.Strategy.LotSize, dryRun);
//        }
//        catch (Exception ex)
//        {
//            Console.Error.WriteLine($"Shoonya setup failed: {ex.Message}");
//            return null;
//        }
//    }

//    public async Task PrepareAsync(IReadOnlyList<OptionContract> contracts)
//    {
//        foreach (OptionContract contract in contracts)
//        {
//            try
//            {
//                Resolved r = await ResolveAsync(contract);
//                Console.WriteLine($"Shoonya: {contract.TradingSymbol} -> {r.Tsym}, lot size {r.LotSize}.");
//            }
//            catch (Exception ex)
//            {
//                Console.Error.WriteLine($"Shoonya: could not prepare {contract.TradingSymbol}: {ex.Message}");
//            }
//        }
//    }

//    /// <summary>Never throws: a problem is printed instead.</summary>
//    public async Task MirrorAsync(bool buy, OptionContract contract, decimal limitPrice)
//    {
//        try
//        {
//            if (buy)
//            {
//                await BuyAsync(contract, limitPrice);
//            }
//            else
//            {
//                await SellAsync(limitPrice);
//            }
//        }
//        catch (Exception ex)
//        {
//            Console.Error.WriteLine($"SHOONYA {(buy ? "BUY" : "SELL")} FAILED for {contract.TradingSymbol}: {ex.Message}");
//            if (!buy)
//            {
//                Console.Error.WriteLine("Check your Shoonya positions and square off manually NOW if needed.");
//            }
//        }
//    }

//    private async Task BuyAsync(OptionContract contract, decimal limitPrice)
//    {
//        if (_openSymbol is not null)
//        {
//            Console.Error.WriteLine($"Shoonya: already holding {_openSymbol} from this run; skipping a second buy.");
//            return;
//        }

//        Resolved r = await ResolveAsync(contract);
//        int quantity = _lots * r.LotSize;

//        Console.WriteLine($"Shoonya: BUY {r.Tsym} x {quantity} ({_lots} lot(s), {PriceText(limitPrice)}).");

//        if (_dryRun)
//        {
//            Console.WriteLine("[DRY RUN] Shoonya order not sent.");
//        }
//        else
//        {
//            MirrorResult result = await _broker.PlaceAsync(MakeOrder(Side.Buy, r.Tsym, quantity, limitPrice));
//            if (!result.Success)
//            {
//                Console.Error.WriteLine($"SHOONYA BUY FAILED for {r.Tsym}: {result.Error}");
//                return;
//            }

//            _buyOrderNo = result.OrderId;
//            Console.WriteLine($"Shoonya: buy order accepted (order no {_buyOrderNo}).");
//        }

//        _openSymbol = r.Tsym;
//        _boughtQuantity = quantity;
//    }

//    private async Task SellAsync(decimal limitPrice)
//    {
//        if (_openSymbol is null)
//        {
//            Console.Error.WriteLine(
//                "Shoonya: nothing to sell, because this run has no mirrored Shoonya buy. " +
//                "Skipping so that no short position is opened by accident.");
//            return;
//        }

//        string symbol = _openSymbol;

//        if (_dryRun)
//        {
//            Console.WriteLine($"[DRY RUN] Shoonya would SELL {symbol} x {_boughtQuantity} ({PriceText(limitPrice)}).");
//            ClearPosition();
//            return;
//        }

//        // If the buy limit order is still resting, stop it from filling after we have decided to exit.
//        // "Already complete" is the normal case, so a refusal here is expected and ignored.
//        if (_buyOrderNo is not null)
//        {
//            MirrorResult cancel = await _client.CancelOrderAsync(_buyOrderNo);
//            if (cancel.Success)
//            {
//                Console.WriteLine("Shoonya: cancelled the unfilled part of the buy order.");
//            }
//        }

//        int? held = await _client.GetNetQuantityAsync(Exchange, symbol, _product);
//        if (held is null)
//        {
//            // Selling blind could open a short position; not selling could leave a long one. Say so and let the person decide.
//            Console.Error.WriteLine(
//                $"SHOONYA SELL NOT SENT for {symbol}: the position book could not be read. " +
//                "Check your Shoonya positions and square off manually NOW if needed.");
//            return;
//        }

//        int quantity = Math.Min(held.Value, _boughtQuantity);
//        if (quantity <= 0)
//        {
//            Console.WriteLine($"Shoonya: no open quantity in {symbol} (the buy was not filled), so there is nothing to sell.");
//            ClearPosition();
//            return;
//        }

//        Console.WriteLine($"Shoonya: SELL {symbol} x {quantity} ({PriceText(limitPrice)}).");
//        MirrorResult result = await _broker.PlaceAsync(MakeOrder(Side.Sell, symbol, quantity, limitPrice));
//        if (!result.Success)
//        {
//            Console.Error.WriteLine(
//                $"SHOONYA SELL FAILED for {symbol}: {result.Error}. Check your Shoonya positions and square off manually NOW.");
//            return;
//        }

//        Console.WriteLine($"Shoonya: sell order accepted (order no {result.OrderId}).");
//        ClearPosition();
//    }

//    private MirrorOrder MakeOrder(Side side, string tsym, int quantity, decimal limitPrice) => new()
//    {
//        Exchange = Exchange,
//        ShoonyaSymbol = tsym,
//        Underlying = _underlying,
//        Quantity = quantity,
//        Side = side,
//        Kind = OrderKind.Limit,
//        Product = _product,
//        Price = limitPrice,
//        Tag = OrderTag
//    };

//    /// <summary>Finds the Shoonya symbol and lot size for a Sharekhan contract; remembered for the SELL and for later calls.</summary>
//    private async Task<Resolved> ResolveAsync(OptionContract contract)
//    {
//        if (_resolved.TryGetValue(contract.Code, out Resolved? known))
//        {
//            return known;
//        }

//        string guess = ShoonyaSymbols.Build(_underlying, contract.Expiry, contract.Type, contract.Strike);
//        OptionQuote? quote = await _client.ResolveOptionAsync(Exchange, guess, contract.Strike, contract.Type);

//        Resolved resolved;
//        if (quote is not null)
//        {
//            resolved = new Resolved(quote.Tsym, quote.LotSize > 0 ? quote.LotSize : _fallbackLotSize);
//        }
//        else
//        {
//            // Not confirmed (chain call failed, or the symbol pattern differs). Try the built symbol with the strategy's
//            // lot size: if it is wrong Shoonya rejects the order, which is reported and costs nothing.
//            Console.WriteLine(
//                $"Shoonya: could not confirm {guess} in the option chain; using it as is with lot size {_fallbackLotSize}.");
//            resolved = new Resolved(guess, _fallbackLotSize);
//        }

//        _resolved[contract.Code] = resolved;
//        return resolved;
//    }

//    private static string PriceText(decimal limitPrice) =>
//        $"LIMIT {limitPrice.ToString("0.00", CultureInfo.InvariantCulture)}";

//    private void ClearPosition()
//    {
//        _openSymbol = null;
//        _buyOrderNo = null;
//        _boughtQuantity = 0;
//    }
//}