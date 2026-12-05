using System.Collections.Concurrent;
using System.Globalization;
using SharekhanLogin.Mirroring;

namespace SharekhanLogin;

/// <summary>
/// Repeats every Sharekhan option order in a Shoonya account (a buy-first strategy, or a short-selling one: sell first, buy
/// back later). Shoonya.cs does the talking (login, option chain, place and cancel order, position book); this class decides
/// what to send and when, and does NOT use any WebSocket:
///   * the contract is looked up through Shoonya's option chain, ahead of time when the strategy has picked its options
///     (and again when the order is due if that lookup failed);
///   * the opening order is a limit order at the same price as the Sharekhan order, for the configured lots of Shoonya's own
///     lot size;
///   * a closing order (a SELL, or a BUY-back when short selling) is only sent for a position this run opened on Shoonya, and
///     only for the quantity the position book shows in that direction, so a mirror can never open a position by itself;
///   * on exit, any unfilled part of the opening order is cancelled first.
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

    // The contract cache (see ContractCache): the options already looked up today, saved so that a later run does not ask
    // Shoonya for them again. Unlike the other brokers there is no whole list to download: each picked contract is one lookup,
    // so the saved list grows by the contracts each run needs.
    private readonly bool _useCache;
    private readonly string _cacheName;
    private readonly object _cacheLock = new();
    private List<OptionQuote>? _saved;
    private readonly ConcurrentDictionary<string, bool> _fromSaved = new();

    // What this run has opened on Shoonya and not yet closed.
    private string? _openSymbol;
    private string? _openOrderNo;
    private bool _openedShort;     // the position is short (opened by a SELL), so it is closed by BUYs
    private int _openQuantity;     // opened and not yet closed; goes down when only the target lots are closed
    private int _openLotSize;
    private bool _closedOut;       // this run's position was closed in full (so a later closing order has nothing left to do)

    public ShoonyaOrderMirror(ShoonyaConfig cfg, ShoonyaClient client, StrategySettings strategy)
    {
        _cfg = cfg;
        _client = client;
        _sender = new ShoonyaMirror(cfg, client);
        _underlying = strategy.Underlying;
        _lots = cfg.Lots ?? strategy.Lots;
        _fallbackLotSize = strategy.LotSize;
        _dryRun = strategy.DryRun || cfg.DryRun;
        _useCache = strategy.UseContractCache;
        _cacheName = $"shoonya_NFO_{_underlying.ToUpperInvariant()}";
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
                    : $"Shoonya: {contract.Type} {contract.Strike} -> {option.Tsym} (lot size {option.LotSize})" +
                      (_fromSaved.ContainsKey(contract.Code) ? " from today's saved list." : "."));
            }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Shoonya: looking up the option details failed: {ex.Message}");
        }
    }

    public async Task<bool> MirrorAsync(bool buy, bool opening, OptionContract contract, decimal limitPrice, ExitPart part = ExitPart.All)
    {
        try
        {
            return opening
                ? await OpenAsync(buy, contract, limitPrice)
                : await CloseAsync(buy, limitPrice, part);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SHOONYA {Verb(buy)} FAILED for {contract.TradingSymbol}: {ex.Message}");
            if (!opening)
            {
                Console.Error.WriteLine("Check your Shoonya positions and square off manually NOW if needed.");
            }

            return false;
        }
    }

    private static string Verb(bool buy) => buy ? "BUY" : "SELL";

    private async Task<bool> OpenAsync(bool buy, OptionContract contract, decimal limitPrice)
    {
        string verb = Verb(buy);
        if (_openSymbol is not null)
        {
            Console.Error.WriteLine($"Shoonya: already holding {_openSymbol} from this run; skipping a second {verb.ToLowerInvariant()}.");
            return false;
        }

        OptionQuote? option = await FindAsync(contract);
        if (option is null)
        {
            Console.Error.WriteLine(
                $"SHOONYA {verb} SKIPPED: Shoonya's option chain has no contract matching {contract.TradingSymbol} " +
                $"({_underlying} {contract.Type} {contract.Strike} expiring {contract.Expiry:dd-MMM-yyyy}).");
            return false;
        }

        int quantity = _lots * (option.LotSize > 0 ? option.LotSize : _fallbackLotSize);
        Console.WriteLine($"Shoonya: {verb} {option.Tsym} x {quantity} ({_lots} lot(s), {PriceText(limitPrice)}).");

        if (_dryRun)
        {
            Console.WriteLine("[DRY RUN] Shoonya order not sent.");
        }
        else
        {
            MirrorResult result = await _sender.PlaceAsync(Order(contract, option.Tsym, buy ? Side.Buy : Side.Sell, quantity, limitPrice));
            if (!result.Success)
            {
                Console.Error.WriteLine($"SHOONYA {verb} FAILED for {contract.TradingSymbol}: {result.Error}");
                return false;
            }

            _openOrderNo = result.OrderId;
            Console.WriteLine($"Shoonya: {verb.ToLowerInvariant()} order accepted (order no {result.OrderId ?? "?"}).");
        }

        _openSymbol = option.Tsym;
        _openedShort = !buy;
        _openQuantity = quantity;
        _openLotSize = option.LotSize > 0 ? option.LotSize : _fallbackLotSize;
        _closedOut = false;
        return true;
    }

    /// <summary>
    /// Closes (part of) what this run opened: a SELL for a bought position, a BUY-back for a short one
    /// (<paramref name="buy"/> is true then). The quantity is capped by what the account really holds in that direction.
    /// </summary>
    private async Task<bool> CloseAsync(bool buy, decimal limitPrice, ExitPart part)
    {
        string verb = Verb(buy);
        string opened = buy ? "short sell" : "buy";
        if (_openSymbol is null)
        {
            if (_closedOut)
            {
                Console.WriteLine($"Shoonya: this run's position is already {(buy ? "bought back" : "sold")} in full; nothing more to {(buy ? "buy back" : "sell")}.");
                return true;
            }

            Console.Error.WriteLine(
                $"Shoonya: nothing to {(buy ? "buy back" : "sell")}, because this run has no mirrored Shoonya {opened}. " +
                $"Skipping so that no {(buy ? "long" : "short")} position is opened by accident.");
            return false;
        }

        string symbol = _openSymbol;

        // Target part: half of this account's lots (rounded up). Otherwise everything still open.
        int wanted = part == ExitPart.Target
            ? Math.Min(_openQuantity, LotSplit.TargetLots(_lots) * _openLotSize)
            : _openQuantity;

        if (_dryRun)
        {
            Console.WriteLine($"[DRY RUN] Shoonya would {verb} {symbol} x {wanted}{PartText(part)} ({PriceText(limitPrice)}).");
            Remaining(_openQuantity - wanted);
            return true;
        }

        // If the opening limit order is still resting, stop it from filling after we have decided to exit.
        // "Already complete" is the normal case, so a failure here is expected and ignored.
        if (_openOrderNo is not null)
        {
            string openOrderNo = _openOrderNo;
            _openOrderNo = null; // only once: a retried exit must not cancel again
            MirrorResult cancel = await _client.CancelOrderAsync(openOrderNo);
            if (cancel.Success)
            {
                Console.WriteLine($"Shoonya: cancelled the unfilled part of the {opened} order.");
            }
        }

        // The position book is what stops a closing order from opening a position the other way, so a hiccup is retried briefly.
        int? net = null;
        for (int attempt = 1; attempt <= 3 && net is null; attempt++)
        {
            net = await _client.GetNetQuantityAsync(Exchange, symbol, _cfg.ToProductKind());
            if (net is null && attempt < 3)
            {
                await Task.Delay(400);
            }
        }

        if (net is null)
        {
            Console.Error.WriteLine(
                $"SHOONYA {verb} NOT SENT: the position book could not be read, so the quantity held in {symbol} is unknown. " +
                "Check your Shoonya positions and square off manually NOW if needed.");
            return false;
        }

        int held = _openedShort ? -net.Value : net.Value; // a short position shows as a negative net quantity
        int quantity = Math.Min(held, wanted);
        if (quantity <= 0)
        {
            Console.WriteLine($"Shoonya: no open {(_openedShort ? "short " : "")}quantity in {symbol} (the {opened} was not filled), so there is nothing to {(buy ? "buy back" : "sell")}.");
            ClearPosition();
            return true;
        }

        Console.WriteLine($"Shoonya: {verb} {symbol} x {quantity}{PartText(part)} ({PriceText(limitPrice)}).");
        MirrorResult result = await _sender.PlaceAsync(
            Order(null, symbol, buy ? Side.Buy : Side.Sell, quantity, limitPrice));
        if (!result.Success)
        {
            Console.Error.WriteLine($"SHOONYA {verb} FAILED for {symbol}: {result.Error}");
            Console.Error.WriteLine("Check your Shoonya positions and square off manually NOW if needed.");
            return false;
        }

        Console.WriteLine($"Shoonya: {verb.ToLowerInvariant()} order accepted (order no {result.OrderId ?? "?"}).");

        // What is left is what the account holds (never more than this run opened) minus what was just closed.
        Remaining(Math.Max(0, Math.Min(held, _openQuantity) - quantity));
        return true;
    }

    private static string PartText(ExitPart part) => part == ExitPart.Target ? " (target lots only)" : "";

    /// <summary>Records what is still open after a closing order; nothing left means the position is closed.</summary>
    private void Remaining(int quantity)
    {
        if (quantity > 0)
        {
            _openQuantity = quantity;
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

        // Looked up earlier today: no need to ask Shoonya again.
        OptionQuote? saved = SavedOption(seed);
        if (saved is not null)
        {
            _found[contract.Code] = saved;
            _fromSaved[contract.Code] = true;
            return saved;
        }

        OptionQuote? option = await _client.ResolveOptionAsync(Exchange, seed, contract.Strike, contract.Type);
        if (option is not null)
        {
            _found[contract.Code] = option;
            Remember(option);
        }

        return option;
    }

    /// <summary>The option called <paramref name="tsym"/> from today's saved list, or null (also when saving is switched off).</summary>
    private OptionQuote? SavedOption(string tsym)
    {
        if (!_useCache)
        {
            return null;
        }

        lock (_cacheLock)
        {
            if (_saved is null)
            {
                _saved = ContractCache.TryLoad<OptionQuote>(_cacheName) ?? new List<OptionQuote>();
                if (_saved.Count > 0)
                {
                    Console.WriteLine($"Shoonya: using today's saved contract list ({_saved.Count} option(s)) from {ContractCache.PathFor(_cacheName)}; options not in it are looked up on Shoonya.");
                }
            }

            return _saved.FirstOrDefault(o => o.Tsym.Equals(tsym, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Adds a freshly looked-up option to today's saved list. Never throws.</summary>
    private void Remember(OptionQuote option)
    {
        if (!_useCache)
        {
            return;
        }

        lock (_cacheLock)
        {
            if (_saved is null)
            {
                _saved = ContractCache.TryLoad<OptionQuote>(_cacheName) ?? new List<OptionQuote>();
            }

            // The price and open interest in a chain row are live values; only the contract details are worth keeping.
            _saved.RemoveAll(o => o.Tsym.Equals(option.Tsym, StringComparison.OrdinalIgnoreCase));
            _saved.Add(new OptionQuote
            {
                Tsym = option.Tsym,
                Strike = option.Strike,
                Type = option.Type,
                Token = option.Token,
                LotSize = option.LotSize,
                TickSize = option.TickSize,
                Expiry = option.Expiry
            });
            ContractCache.Save(_cacheName, _saved);
        }
    }

    private string PriceText(decimal limitPrice) =>
        $"LIMIT {limitPrice.ToString("0.00", CultureInfo.InvariantCulture)}";

    private void ClearPosition()
    {
        _openSymbol = null;
        _openOrderNo = null;
        _openQuantity = 0;
        _closedOut = true;
    }
}
