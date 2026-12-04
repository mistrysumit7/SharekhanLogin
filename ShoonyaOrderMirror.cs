using System.Collections.Concurrent;
using System.Globalization;
using SharekhanLogin.Mirroring;

namespace SharekhanLogin;

/// <summary>
/// Repeats every Sharekhan option buy/sell in a Shoonya account. Shoonya.cs does the talking (login, option chain, place
/// and cancel order, position book); this class decides what to send and when, and does NOT use any WebSocket:
///   * the contract is looked up through Shoonya's option chain, ahead of time when the strategy has picked its options
///     (and again when the order is due if that lookup failed);
///   * a buy is a limit order at the same price as the Sharekhan order, for the configured lots of Shoonya's own lot size;
///   * a SELL is only sent for a position this run bought on Shoonya, and only for the quantity the position book shows,
///     so a mirror can never open a short option position by itself;
///   * on exit, any unfilled part of the buy order is cancelled first.
/// A Shoonya failure is reported loudly but never stops the strategy.
/// </summary>
internal sealed class ShoonyaOrderMirror : IOrderMirror
{
    private const string Exchange = "NFO";
    private const string OrderTag = "SKMIRROR";

    private readonly ShoonyaConfig _cfg;
    private readonly ShoonyaClient _client;
    private readonly ShoonyaMirror _sender;
    private readonly string _underlying;
    private readonly int _lots;
    private readonly int _fallbackLotSize;
    private readonly bool _dryRun;

    // Shoonya's twin of each Sharekhan contract (by scrip code); only successful lookups are kept.
    private readonly ConcurrentDictionary<string, OptionQuote> _found = new();

    // What this run has bought on Shoonya and not yet sold.
    private string? _openSymbol;
    private string? _buyOrderNo;
    private int _boughtQuantity;   // bought and not yet sold; goes down when only the target lots are sold
    private int _boughtLotSize;
    private bool _soldOut;         // this run's position was sold in full (so a later sell has nothing left to do)

    public ShoonyaOrderMirror(ShoonyaConfig cfg, ShoonyaClient client, StrategySettings strategy)
    {
        _cfg = cfg;
        _client = client;
        _sender = new ShoonyaMirror(cfg, client);
        _underlying = strategy.Underlying;
        _lots = cfg.Lots ?? strategy.Lots;
        _fallbackLotSize = strategy.LotSize;
        _dryRun = strategy.DryRun || cfg.DryRun;
    }

    public string Name => "Shoonya";

    public string Describe() =>
        $"Shoonya {(_dryRun ? "DRY RUN" : "LIVE")} - {_lots} lot(s), LIMIT {_cfg.Product}";

    /// <summary>
    /// Signs in and returns the mirror, or null (after printing why) if the login or the session check fails.
    /// Order of attempts: the configured access token (ShoonyaConfig.AccessToken / SHOONYA_ACCESS_TOKEN), today's saved
    /// token, then the browser login. After the last two, the token is printed so it can be pasted into the settings.
    /// </summary>
    public static async Task<ShoonyaOrderMirror?> CreateAsync(SharekhanOptions options, ShoonyaConfig cfg)
    {
        try
        {
            string? problem = cfg.Validate();
            if (problem is not null)
            {
                Console.Error.WriteLine($"Shoonya setup failed: {problem}");
                return null;
            }

            var client = new ShoonyaClient(cfg);
            var auth = new ShoonyaAuth(cfg);
            SessionCheck state;
            string detail;
            bool usedConfiguredToken = false;

            // 1) An access token from the settings (Shoonya:AccessToken / SHOONYA_ACCESS_TOKEN): no login if it still works.
            if (!string.IsNullOrWhiteSpace(cfg.AccessToken))
            {
                (state, detail) = await client.ValidateSessionAsync();
                if (state == SessionCheck.Expired)
                {
                    Console.WriteLine($"Shoonya: the configured access token is not valid any more ({detail}); signing in again.");
                    cfg.AccessToken = "";
                }
                else
                {
                    usedConfiguredToken = true;
                    Console.WriteLine(state == SessionCheck.Unknown
                        ? $"Shoonya: using the configured access token (could not confirm it: {detail}); carrying on."
                        : "Shoonya: signed in with the configured access token.");
                }
            }

            // 2) Otherwise today's saved token, then the browser login.
            if (!usedConfiguredToken)
            {
                if (!await auth.EnsureLoggedInAsync())
                {
                    return null;
                }

                (state, detail) = await client.ValidateSessionAsync();

                if (state == SessionCheck.Expired && auth.UsedCachedToken)
                {
                    Console.WriteLine("Shoonya: the token saved earlier today has expired; signing in again.");
                    if (!await auth.EnsureLoggedInAsync(forceFresh: true))
                    {
                        return null;
                    }

                    (state, detail) = await client.ValidateSessionAsync();
                }

                if (state == SessionCheck.Expired)
                {
                    Console.Error.WriteLine($"Shoonya setup failed: the session is not valid ({detail}).");
                    return null;
                }

                if (state == SessionCheck.Unknown)
                {
                    Console.WriteLine($"Shoonya: could not confirm the session ({detail}); carrying on.");
                }

                PrintAccessToken(cfg, auth.UsedCachedToken ? "saved earlier today" : "new sign-in");
            }

            Console.WriteLine("Shoonya: signed in. Option details are looked up when the contracts are picked.");
            return new ShoonyaOrderMirror(cfg, client, options.Strategy);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Shoonya setup failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Prints today's access token so it can be pasted into ShoonyaConfig.AccessToken (or the environment) to skip the
    /// browser login on later runs. Anyone holding it can trade in the account, so keep it out of source control.
    /// </summary>
    private static void PrintAccessToken(ShoonyaConfig cfg, string source)
    {
        Console.WriteLine();
        Console.WriteLine($"Shoonya access token ({source}; it expires today):");
        Console.WriteLine($"  UserId      : {cfg.UserId}");
        Console.WriteLine($"  AccessToken : {cfg.AccessToken}");
        Console.WriteLine("  To skip the browser login on later runs today, paste both into ShoonyaConfig (Shoonya.cs), the Shoonya");
        Console.WriteLine("  settings, or the SHOONYA_USER_ID / SHOONYA_ACCESS_TOKEN environment variables.");
        Console.WriteLine();
    }

    public async Task PrepareAsync(IReadOnlyList<OptionContract> contracts)
    {
        try
        {
            await Task.WhenAll(contracts.Select(async contract =>
            {
                OptionQuote? option = await FindAsync(contract);
                Console.WriteLine(option is null
                    ? $"Shoonya: no option found yet for {contract.TradingSymbol} {contract.Strike} {contract.Type}; " +
                      "it will be looked up again when the order is due."
                    : $"Shoonya: {contract.Type} {contract.Strike} -> {option.Tsym} (lot size {option.LotSize}).");
            }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Shoonya: looking up the option details failed: {ex.Message}");
        }
    }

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
            Console.Error.WriteLine($"SHOONYA {(buy ? "BUY" : "SELL")} FAILED for {contract.TradingSymbol}: {ex.Message}");
            if (!buy)
            {
                Console.Error.WriteLine("Check your Shoonya positions and square off manually NOW if needed.");
            }

            return false;
        }
    }

    private async Task<bool> BuyAsync(OptionContract contract, decimal limitPrice)
    {
        if (_openSymbol is not null)
        {
            Console.Error.WriteLine($"Shoonya: already holding {_openSymbol} from this run; skipping a second buy.");
            return false;
        }

        OptionQuote? option = await FindAsync(contract);
        if (option is null)
        {
            Console.Error.WriteLine(
                $"SHOONYA BUY SKIPPED: Shoonya's option chain has no contract matching {contract.TradingSymbol} " +
                $"({_underlying} {contract.Type} {contract.Strike} expiring {contract.Expiry:dd-MMM-yyyy}).");
            return false;
        }

        int quantity = _lots * (option.LotSize > 0 ? option.LotSize : _fallbackLotSize);
        Console.WriteLine($"Shoonya: BUY {option.Tsym} x {quantity} ({_lots} lot(s), {PriceText(limitPrice)}).");

        if (_dryRun)
        {
            Console.WriteLine("[DRY RUN] Shoonya order not sent.");
        }
        else
        {
            MirrorResult result = await _sender.PlaceAsync(Order(contract, option.Tsym, Side.Buy, quantity, limitPrice));
            if (!result.Success)
            {
                Console.Error.WriteLine($"SHOONYA BUY FAILED for {contract.TradingSymbol}: {result.Error}");
                return false;
            }

            _buyOrderNo = result.OrderId;
            Console.WriteLine($"Shoonya: buy order accepted (order no {result.OrderId ?? "?"}).");
        }

        _openSymbol = option.Tsym;
        _boughtQuantity = quantity;
        _boughtLotSize = option.LotSize > 0 ? option.LotSize : _fallbackLotSize;
        _soldOut = false;
        return true;
    }

    private async Task<bool> SellAsync(decimal limitPrice, SellPart part)
    {
        if (_openSymbol is null)
        {
            if (_soldOut)
            {
                Console.WriteLine("Shoonya: this run's position is already sold in full; nothing more to sell.");
                return true;
            }

            Console.Error.WriteLine(
                "Shoonya: nothing to sell, because this run has no mirrored Shoonya buy. " +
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
            Console.WriteLine($"[DRY RUN] Shoonya would SELL {symbol} x {wanted}{PartText(part)} ({PriceText(limitPrice)}).");
            Remaining(_boughtQuantity - wanted);
            return true;
        }

        // If the buy limit order is still resting, stop it from filling after we have decided to exit.
        // "Already complete" is the normal case, so a failure here is expected and ignored.
        if (_buyOrderNo is not null)
        {
            string buyOrderNo = _buyOrderNo;
            _buyOrderNo = null; // only once: a retried sell must not cancel again
            MirrorResult cancel = await _client.CancelOrderAsync(buyOrderNo);
            if (cancel.Success)
            {
                Console.WriteLine("Shoonya: cancelled the unfilled part of the buy order.");
            }
        }

        // The position book is what stops a sell from opening a short position, so a hiccup is retried briefly.
        int? held = null;
        for (int attempt = 1; attempt <= 3 && held is null; attempt++)
        {
            held = await _client.GetNetQuantityAsync(Exchange, symbol, _cfg.ToProductKind());
            if (held is null && attempt < 3)
            {
                await Task.Delay(400);
            }
        }

        if (held is null)
        {
            Console.Error.WriteLine(
                $"SHOONYA SELL NOT SENT: the position book could not be read, so the quantity held in {symbol} is unknown. " +
                "Check your Shoonya positions and square off manually NOW if needed.");
            return false;
        }

        int quantity = Math.Min(held.Value, wanted);
        if (quantity <= 0)
        {
            Console.WriteLine($"Shoonya: no open quantity in {symbol} (the buy was not filled), so there is nothing to sell.");
            ClearPosition();
            return true;
        }

        Console.WriteLine($"Shoonya: SELL {symbol} x {quantity}{PartText(part)} ({PriceText(limitPrice)}).");
        MirrorResult result = await _sender.PlaceAsync(
            Order(null, symbol, Side.Sell, quantity, limitPrice));
        if (!result.Success)
        {
            Console.Error.WriteLine($"SHOONYA SELL FAILED for {symbol}: {result.Error}");
            Console.Error.WriteLine("Check your Shoonya positions and square off manually NOW if needed.");
            return false;
        }

        Console.WriteLine($"Shoonya: sell order accepted (order no {result.OrderId ?? "?"}).");

        // What is left is what the account holds (never more than this run bought) minus what was just sold.
        Remaining(Math.Max(0, Math.Min(held.Value, _boughtQuantity) - quantity));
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

    private MirrorOrder Order(OptionContract? contract, string symbol, Side side, int quantity, decimal limitPrice) => new()
    {
        Exchange = Exchange,
        ShoonyaSymbol = symbol,
        Underlying = _underlying,
        Strike = contract?.Strike ?? 0m,
        OptionType = contract?.Type ?? "CE",
        Expiry = contract?.Expiry,
        Quantity = quantity,
        Side = side,
        Kind = OrderKind.Limit,
        Product = _cfg.ToProductKind(),
        Price = limitPrice,
        Tag = OrderTag
    };

    private async Task<OptionQuote?> FindAsync(OptionContract contract)
    {
        if (_found.TryGetValue(contract.Code, out OptionQuote? known))
        {
            return known;
        }

        string seed = ShoonyaSymbols.Build(_underlying, contract.Expiry, contract.Type, contract.Strike);
        OptionQuote? option = await _client.ResolveOptionAsync(Exchange, seed, contract.Strike, contract.Type);
        if (option is not null)
        {
            _found[contract.Code] = option;
        }

        return option;
    }

    private string PriceText(decimal limitPrice) =>
        $"LIMIT {limitPrice.ToString("0.00", CultureInfo.InvariantCulture)}";

    private void ClearPosition()
    {
        _openSymbol = null;
        _buyOrderNo = null;
        _boughtQuantity = 0;
        _soldOut = true;
    }
}