using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>
/// Repeats every Sharekhan option order in a Motilal Oswal account (a buy-first strategy, or a short-selling one: sell first,
/// buy back later). Motilal.cs does the talking (login token, scrip master, place/cancel order, position book); this class
/// decides what to send and when, and uses NO WebSocket:
///   * the option contract is found in Motilal's NSEFO scrip master (loaded once at start-up);
///   * the opening order is a limit order at the same price as the Sharekhan order, for the configured lots (Motilal orders
///     are in lots);
///   * a closing order (a SELL, or a BUY-back when short selling) is only sent for what this run opened on Motilal, and only
///     for the quantity the position book shows in that direction, so the mirror can never open a position by itself;
///   * with the trailing stop on, the target order closes only the target lots and the final one closes the rest;
///   * before a closing order, an unfilled part of the opening order is cancelled.
/// A Motilal failure is reported loudly but never stops the strategy.
/// </summary>
internal sealed class MotilalOrderMirror : IOrderMirror
{
    private const int MaxPositionReads = 3;

    private readonly MotilalConfig _cfg;
    private readonly MotilalClient _client;
    private readonly Dictionary<(string Type, decimal Strike, DateTime Expiry), MotilalOption> _index;
    private readonly string _underlying;
    private readonly int _lots;
    private readonly int _fallbackLotSize;
    private readonly bool _dryRun;

    // What this run has opened on Motilal and not yet closed (in lots).
    private MotilalOption? _open;
    private string? _openOrderId;
    private bool _openedShort;     // the position is short (opened by a SELL), so it is closed by BUYs
    private int _openLots;
    private bool _closedOut;

    private MotilalOrderMirror(
        MotilalConfig cfg, MotilalClient client, List<MotilalOption> options, StrategySettings strategy)
    {
        _cfg = cfg;
        _client = client;
        _underlying = strategy.Underlying;
        _lots = cfg.Lots ?? strategy.Lots;
        _fallbackLotSize = strategy.LotSize;
        _dryRun = strategy.DryRun || cfg.DryRun;

        _index = new Dictionary<(string, decimal, DateTime), MotilalOption>();
        foreach (MotilalOption option in options)
        {
            // Strikes may be listed in rupees (24100) or in paise (2410000): index both readings.
            _index.TryAdd((option.Type, option.Strike, option.Expiry), option);
            _index.TryAdd((option.Type, option.Strike / 100m, option.Expiry), option);
        }
    }

    public string Name => "Motilal Oswal";

    public string Describe() =>
        $"Motilal Oswal {(_dryRun ? "DRY RUN" : "LIVE")} - {_lots} lot(s), LIMIT {_cfg.Product}";

    // ----------------------------------------------------------------------------------------------------------------
    // Start-up: sign in (configured token, today's saved token, or the browser) and load the scrip master.
    // ----------------------------------------------------------------------------------------------------------------

    private enum Session { Valid, Expired, Rejected, Unknown }

    /// <summary>Signs in and returns the mirror, or null (after printing why) if the sign-in or the scrip load fails.</summary>
    public static async Task<MotilalOrderMirror?> CreateAsync(SharekhanOptions options, MotilalConfig cfg)
    {
        try
        {
            string? problem = cfg.Validate();
            if (problem is not null)
            {
                Console.Error.WriteLine($"Motilal setup failed: {problem}");
                return null;
            }

            var client = new MotilalClient(cfg);
            if (!await SignInAsync(cfg, client))
            {
                return null;
            }

            // A list saved earlier today is used as it is: no download.
            string underlying = options.Strategy.Underlying;
            string cacheName = $"motilal_NSEFO_{underlying.ToUpperInvariant()}";
            List<MotilalOption>? list = options.Strategy.UseContractCache ? ContractCache.TryLoad<MotilalOption>(cacheName) : null;
            string expiries;
            if (list is not null)
            {
                expiries = string.Join(", ", list.Select(o => o.Expiry).Distinct().OrderBy(d => d).Take(6).Select(d => d.ToString("dd-MMM-yyyy")));
                Console.WriteLine($"Motilal: using today's saved {underlying} contract list ({list.Count} options; nearest expiries: {expiries}) from {ContractCache.PathFor(cacheName)}; not downloading the scrip master again.");
            }
            else
            {
                Console.WriteLine("Motilal: loading the NSEFO scrip master (this can take a few seconds)...");
                var loaded = await client.LoadOptionsAsync(underlying, note => Console.WriteLine($"Motilal: {note}."));
                if (loaded is null)
                {
                    Console.Error.WriteLine("Motilal setup failed: the scrip master could not be loaded, so the option contract cannot be found.");
                    return null;
                }

                int total;
                (list, total) = loaded.Value;
                expiries = string.Join(", ", list.Select(o => o.Expiry).Distinct().OrderBy(d => d).Take(6).Select(d => d.ToString("dd-MMM-yyyy")));
                Console.WriteLine($"Motilal: scrip master loaded ({total} NSEFO rows, {list.Count} {underlying} options; nearest expiries: {expiries}).");
                if (options.Strategy.UseContractCache)
                {
                    ContractCache.Save(cacheName, list);
                }
            }

            return new MotilalOrderMirror(cfg, client, list, options.Strategy);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Motilal setup failed: {ex.Message}");
            return null;
        }
    }

    private static async Task<bool> SignInAsync(MotilalConfig cfg, MotilalClient client)
    {
        // 1) The configured token, then today's saved one. Each is tried only if it is there, and kept only if it works.
        var candidates = new List<(string Token, string Source)>();
        string configured = MotilalClient.ExtractToken(cfg.AuthToken);
        if (configured.Length > 0) candidates.Add((configured, "configured"));
        if (ReadCache(cfg) is { } cached && cached != configured) candidates.Add((cached, "saved earlier today"));

        foreach ((string token, string source) in candidates)
        {
            client.AuthToken = token;
            (Session state, string detail) = await CheckSessionAsync(cfg, client);

            if (state == Session.Rejected)
            {
                Console.Error.WriteLine($"Motilal setup failed: the request was refused ({detail}).");
                return false;
            }

            if (state != Session.Expired)
            {
                Console.WriteLine(state == Session.Unknown
                    ? $"Motilal: using the {source} auth token (could not confirm it: {detail}); carrying on."
                    : $"Motilal: signed in with the {source} auth token.");
                if (source != "configured")
                {
                    PrintToken(token, source, cfg);
                }

                return true;
            }

            Console.WriteLine($"Motilal: the {source} auth token is not valid any more ({detail}).");
        }

        // 2) The portal login in the browser: log in, then paste the address you are sent to (or just the authtoken).
        string url = $"{cfg.LoginUrl}?apikey={Uri.EscapeDataString(cfg.ApiKey)}";
        Console.WriteLine("Motilal: signing in. Opening the login page; log in with your trading ID and password:");
        Console.WriteLine(url);
        ConsoleHelpers.TryOpenBrowser(url);
        Console.WriteLine("Motilal: afterwards, paste the full redirected URL (or only the authtoken value) and press Enter:");

        string? pasted = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(pasted))
        {
            Console.Error.WriteLine("Motilal setup failed: no auth token was entered.");
            return false;
        }

        // Whatever the server says next, keep the token: it is printed and saved right away (like the Shoonya one), so a
        // setting can be fixed and the app run again without another login.
        string fresh = MotilalClient.ExtractToken(pasted);
        if (fresh.Length == 0)
        {
            Console.Error.WriteLine("Motilal setup failed: no authtoken was found in what was pasted.");
            return false;
        }

        WriteCache(cfg, fresh);
        PrintToken(fresh, "new sign-in", cfg);

        client.AuthToken = fresh;
        (Session after, string why) = await CheckSessionAsync(cfg, client);
        if (after is Session.Expired or Session.Rejected)
        {
            Console.Error.WriteLine($"Motilal setup failed: the auth token was not accepted ({why}).");
            if (await DiagnoseAsync(cfg, client))
            {
                Console.WriteLine("Motilal: signed in.");
                return true;
            }

            return false;
        }

        Console.WriteLine("Motilal: signed in.");
        return true;
    }

    /// <summary>
    /// The server refused a token that was issued a moment ago. Shows what was sent (secrets shortened) and repeats the
    /// read-only position-book check with other settings, so it is clear what the server accepts. Nothing is ordered.
    /// The variations are: the other generation of endpoints (v1 or v2/v4), your real IP/MAC in the headers and, when you
    /// type your client code, the vendorinfo header. The first one that is accepted is used for this run (and printed, so it
    /// can be made permanent in the settings); the token is already saved either way.
    /// </summary>
    private static async Task<bool> DiagnoseAsync(MotilalConfig cfg, MotilalClient client)
    {
        const string OldPosition = "/rest/book/v1/getposition", OldPlace = "/rest/trans/v1/placeorder", OldCancel = "/rest/trans/v1/cancelorder";
        const string NewPosition = "/rest/book/v4/getposition", NewPlace = "/rest/trans/v2/placeorder", NewCancel = "/rest/trans/v2/cancelorder";

        Console.Error.WriteLine("Motilal: the token was issued just now, so this is not the usual 6 AM expiry. What this app sent:");
        Console.Error.WriteLine(client.DescribeRequest());

        var real = await client.DetectClientInfoAsync();
        string? publicIp = real is { PublicIpFound: true } found ? found.PublicIp : null;
        Console.Error.WriteLine(publicIp is null
            ? "Motilal: this computer's public IPv4 address could not be looked up."
            : $"Motilal: this computer's public IPv4 address, as the internet sees it, is {publicIp}.");

        bool usesNew = cfg.PositionPath == NewPosition;
        (string Position, string Place, string Cancel) other = usesNew ? (OldPosition, OldPlace, OldCancel) : (NewPosition, NewPlace, NewCancel);
        string otherName = usesNew ? "the older v1 endpoints" : "the newer v2/v4 endpoints";

        (string PublicIp, string LocalIp, string Mac)? realInfo =
            real is { } r && (r.PublicIp != cfg.ClientPublicIp || r.LocalIp != cfg.ClientLocalIp || r.Mac != cfg.MacAddress)
                ? (r.PublicIp, r.LocalIp, r.Mac)
                : null;

        Console.Error.WriteLine("Motilal: retrying the same read-only check (position book; nothing is ordered) with other settings:");

        // One probe = the configured settings with some of them swapped; kept for the run only when the server accepts it.
        async Task<bool> ProbeAsync(bool otherEndpoints, bool realAddresses, string? vendorValue)
        {
            if ((realAddresses && realInfo is null) || (!otherEndpoints && !realAddresses && vendorValue is null))
            {
                return false;
            }

            var parts = new List<string>();
            if (otherEndpoints) parts.Add(otherName);
            if (realAddresses) parts.Add($"your real addresses (public {realInfo!.Value.PublicIp}, local {realInfo.Value.LocalIp}, MAC {realInfo.Value.Mac})");
            if (vendorValue is not null) parts.Add($"vendorinfo = {vendorValue}");
            string label = string.Join(" + ", parts);

            (string pos, string place, string cancel, string vendor) = (cfg.PositionPath, cfg.PlaceOrderPath, cfg.CancelOrderPath, cfg.VendorInfo);
            var previousInfo = client.ClientInfoOverride;

            if (otherEndpoints) (cfg.PositionPath, cfg.PlaceOrderPath, cfg.CancelOrderPath) = other;
            if (realAddresses) client.ClientInfoOverride = realInfo;
            if (vendorValue is not null) cfg.VendorInfo = vendorValue;

            bool accepted = false;
            try
            {
                MotilalReply reply = (await client.GetPositionsAsync()).Reply;
                Console.Error.WriteLine($"    - {label}: {(reply.Ok ? "ACCEPTED" : reply.Describe())}");
                accepted = reply.Ok;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Console.Error.WriteLine($"    - {label}: no answer ({ex.Message})");
            }

            if (accepted)
            {
                var fixes = new List<string>();
                if (otherEndpoints) fixes.Add($"PositionPath = {cfg.PositionPath}, PlaceOrderPath = {cfg.PlaceOrderPath}, CancelOrderPath = {cfg.CancelOrderPath}");
                if (realAddresses) fixes.Add($"ClientPublicIp = {realInfo!.Value.PublicIp}, ClientLocalIp = {realInfo.Value.LocalIp}, MacAddress = {realInfo.Value.Mac}");
                if (vendorValue is not null) fixes.Add($"VendorInfo = {vendorValue}");
                Console.Error.WriteLine("Motilal: continuing with those settings for this run. To make them permanent, set in the Motilal settings: " +
                                        string.Join("; ", fixes) + ".");
                return true;
            }

            (cfg.PositionPath, cfg.PlaceOrderPath, cfg.CancelOrderPath, cfg.VendorInfo) = (pos, place, cancel, vendor);
            client.ClientInfoOverride = previousInfo;
            return false;
        }

        // 1) Without asking anything.
        foreach ((bool endpoints, bool addresses) in new[] { (true, false), (false, true), (true, true) })
        {
            if (await ProbeAsync(endpoints, addresses, null))
            {
                return true;
            }
        }

        // 2) The vendorinfo header (your client code), only when it is not set: ask last, because it needs typing.
        string? vendor = null;
        if (string.IsNullOrWhiteSpace(cfg.VendorInfo))
        {
            Console.Error.WriteLine("Motilal: the docs list the header \"vendorinfo\" (your Motilal client code) as mandatory, and it is not set. " +
                                    "To test it now, type your client code and press Enter (just press Enter to skip):");
            vendor = Console.ReadLine()?.Trim();
            if (!string.IsNullOrEmpty(vendor))
            {
                foreach ((bool endpoints, bool addresses) in new[] { (false, false), (true, false), (false, true), (true, true) })
                {
                    if (await ProbeAsync(endpoints, addresses, vendor))
                    {
                        return true;
                    }
                }
            }
        }

        Console.Error.WriteLine("Motilal: nothing was accepted. The token is saved, so after fixing the cause the next run needs no new login. Things to check:");
        int n = 1;
        Console.Error.WriteLine($"  {n++}. IP registration: Motilal's FAQ says orders are accepted only from IP addresses registered in the API portal " +
                                "(My APIs > IP Whitelist; up to two per app; a change takes a few minutes; it must be updated when your network/ISP changes). " +
                                (publicIp is null ? "Register this computer's public IPv4 address." : $"Register {publicIp}.") +
                                " This app connects over IPv4 only (Motilal:ForceIPv4).");
        if (string.IsNullOrWhiteSpace(cfg.VendorInfo))
        {
            Console.Error.WriteLine($"  {n++}. Set Motilal:VendorInfo to your Motilal client code (the docs list the vendorinfo header as mandatory).");
        }

        if (string.IsNullOrWhiteSpace(cfg.ApiSecretKey))
        {
            Console.Error.WriteLine($"  {n++}. The docs also list apisecretkey and accesstoken as mandatory. If you have an API secret for your app, set " +
                                    "Motilal:ApiSecretKey (or MOTILAL_API_SECRET); the app then calls \"get access token\" and sends both.");
        }

        Console.Error.WriteLine($"  {n++}. A newer login may have replaced this token. Log out of Motilal on the website, the mobile app and any other program " +
                                "using this API key, then sign in once here and paste only that newest address.");
        Console.Error.WriteLine($"  {n}. If it still fails, ask Motilal's API support (tradingapi@motilaloswal.com) why error MO8001 appears for a token issued at " +
                                $"{DateTime.Now:HH:mm} (India time) on {DateTime.Now:dd-MMM-yyyy}" +
                                (client.AccessToken.Length > 0 ? ", and mention that \"get access token\" works but the position book says Invalid Token." : "."));
        return false;
    }

    /// <summary>Checks the token with the position book (and gets the access token first when a secret key is set).</summary>
    private static async Task<(Session State, string Detail)> CheckSessionAsync(MotilalConfig cfg, MotilalClient client)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(cfg.ApiSecretKey))
            {
                MotilalReply access = await client.GetAccessTokenAsync();
                if (!access.Ok)
                {
                    return (Classify(access), $"get access token: {access.Describe()}");
                }
            }

            (MotilalReply reply, _) = await client.GetPositionsAsync();
            return reply.Ok ? (Session.Valid, "ok") : (Classify(reply), $"position book: {reply.Describe()}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (Session.Unknown, ex.Message);
        }
    }

    private static Session Classify(MotilalReply reply) =>
        reply.IsRejectedSetup() ? Session.Rejected : reply.IsExpiredSession() ? Session.Expired : Session.Unknown;

    private static string? ReadCache(MotilalConfig cfg)
    {
        try
        {
            if (!File.Exists(cfg.TokenCachePath))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cfg.TokenCachePath));
            string? date = JsonLoose.Text(JsonLoose.Prop(doc.RootElement, "Date"));
            string? token = JsonLoose.Text(JsonLoose.Prop(doc.RootElement, "Token"));
            return date == DateTime.Now.ToString("yyyy-MM-dd") && !string.IsNullOrWhiteSpace(token) ? token : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteCache(MotilalConfig cfg, string token)
    {
        try
        {
            File.WriteAllText(cfg.TokenCachePath,
                JsonSerializer.Serialize(new { Token = token, Date = DateTime.Now.ToString("yyyy-MM-dd") }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Motilal: could not save the token ({ex.Message}); you will sign in again next run.");
        }
    }

    /// <summary>
    /// Prints today's auth token so it can be pasted into MotilalConfig.AuthToken (or MOTILAL_AUTH_TOKEN) to skip the browser
    /// login on later runs. Anyone holding it can trade in the account, so keep it out of source control.
    /// </summary>
    private static void PrintToken(string token, string source, MotilalConfig cfg)
    {
        Console.WriteLine();
        Console.WriteLine($"Motilal auth token ({source}; it expires tomorrow at about 6 AM):");
        Console.WriteLine($"  AuthToken : {token}");
        Console.WriteLine($"  Saved in {cfg.TokenCachePath}: the next run today reuses it without a login. You can also paste it into");
        Console.WriteLine("  MotilalConfig.AuthToken (Motilal.cs), the Motilal settings, or the MOTILAL_AUTH_TOKEN environment variable.");
        Console.WriteLine();
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Contract lookup
    // ----------------------------------------------------------------------------------------------------------------

    public Task PrepareAsync(IReadOnlyList<OptionContract> contracts)
    {
        foreach (OptionContract contract in contracts)
        {
            MotilalOption? option = Find(contract);
            Console.WriteLine(option is null
                ? $"Motilal: no option found for {contract.TradingSymbol} ({_underlying} {contract.Type} {contract.Strike}, expiry {contract.Expiry:dd-MMM-yyyy}); its buy will be skipped."
                : $"Motilal: {contract.Type} {contract.Strike} -> {option.Name} (scrip {option.ScripCode}, lot size {option.MarketLot}).");
        }

        return Task.CompletedTask;
    }

    private MotilalOption? Find(OptionContract contract) =>
        _index.GetValueOrDefault((contract.Type, contract.Strike, contract.Expiry.Date));

    // ----------------------------------------------------------------------------------------------------------------
    // Orders
    // ----------------------------------------------------------------------------------------------------------------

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
            Console.Error.WriteLine($"MOTILAL {Verb(buy)} FAILED for {contract.TradingSymbol}: {ex.Message}");
            if (!opening)
            {
                Console.Error.WriteLine("Check your Motilal positions and square off manually NOW if needed.");
            }

            return false;
        }
    }

    private static string Verb(bool buy) => buy ? "BUY" : "SELL";

    private async Task<bool> OpenAsync(bool buy, OptionContract contract, decimal limitPrice)
    {
        string verb = Verb(buy);
        if (_open is not null)
        {
            Console.Error.WriteLine($"Motilal: already holding {_open.Name} from this run; skipping a second {verb.ToLowerInvariant()}.");
            return false;
        }

        MotilalOption? option = Find(contract);
        if (option is null)
        {
            Console.Error.WriteLine(
                $"MOTILAL {verb} SKIPPED: no Motilal option matches {contract.TradingSymbol} " +
                $"({_underlying} {contract.Type} {contract.Strike} expiring {contract.Expiry:dd-MMM-yyyy}).");
            return false;
        }

        int lotSize = LotSizeOf(option);
        Console.WriteLine($"Motilal: {verb} {option.Name} x {_lots} lot(s) = {_lots * lotSize} qty ({PriceText(limitPrice)}).");

        if (_dryRun)
        {
            Console.WriteLine("[DRY RUN] Motilal order not sent.");
        }
        else
        {
            (MotilalReply reply, string? orderId) = await _client.PlaceOrderAsync(option.ScripCode, buy, _lots, limitPrice);
            if (!reply.Ok)
            {
                Console.Error.WriteLine($"MOTILAL {verb} FAILED for {contract.TradingSymbol}: {reply.Describe()}");
                return false;
            }

            _openOrderId = orderId;
            Console.WriteLine($"Motilal: {verb.ToLowerInvariant()} order accepted (order id {orderId ?? "?"}).");
        }

        _open = option;
        _openedShort = !buy;
        _openLots = _lots;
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
        if (_open is null)
        {
            if (_closedOut)
            {
                Console.WriteLine($"Motilal: this run's position is already {(buy ? "bought back" : "sold")} in full; nothing more to {(buy ? "buy back" : "sell")}.");
                return true;
            }

            Console.Error.WriteLine(
                $"Motilal: nothing to {(buy ? "buy back" : "sell")}, because this run has no mirrored Motilal {opened}. " +
                $"Skipping so that no {(buy ? "long" : "short")} position is opened by accident.");
            return false;
        }

        MotilalOption option = _open;

        // Target part: half of this account's lots (rounded up). Otherwise everything still open.
        int wanted = part == ExitPart.Target
            ? Math.Min(_openLots, LotSplit.TargetLots(_lots))
            : _openLots;

        if (_dryRun)
        {
            Console.WriteLine($"[DRY RUN] Motilal would {verb} {option.Name} x {wanted} lot(s){PartText(part)} ({PriceText(limitPrice)}).");
            Remaining(_openLots - wanted);
            return true;
        }

        // If the opening limit order is still resting, stop it from filling after we have decided to exit.
        // "Already traded" is the normal case, so a failure here is expected and ignored.
        if (_openOrderId is not null)
        {
            string openOrderId = _openOrderId;
            _openOrderId = null; // only once: a retried exit must not cancel again
            MotilalReply cancel = await _client.CancelOrderAsync(openOrderId);
            if (cancel.Ok)
            {
                Console.WriteLine($"Motilal: cancelled the unfilled part of the {opened} order.");
            }
        }

        // The position book is what stops a closing order from opening a position the other way, so a hiccup is retried briefly.
        decimal? netUnits = null;
        string readError = "";
        for (int attempt = 1; attempt <= MaxPositionReads && netUnits is null; attempt++)
        {
            try
            {
                (MotilalReply reply, List<MotilalPosition> rows) = await _client.GetPositionsAsync();
                if (reply.Ok)
                {
                    netUnits = rows.Where(r => r.ScripCode == option.ScripCode && IsFutOptRow(r)).Sum(r => r.Bought - r.Sold);
                }
                else
                {
                    readError = reply.Describe();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                readError = ex.Message;
            }

            if (netUnits is null && attempt < MaxPositionReads)
            {
                await Task.Delay(400);
            }
        }

        if (netUnits is null)
        {
            Console.Error.WriteLine(
                $"MOTILAL {verb} NOT SENT: the position book could not be read ({readError}), so the quantity held in {option.Name} is unknown. " +
                "Check your Motilal positions and square off manually NOW if needed.");
            return false;
        }

        int lotSize = LotSizeOf(option);
        decimal netInUnits = _cfg.PositionInLots ? netUnits.Value * lotSize : netUnits.Value;
        decimal units = _openedShort ? -netInUnits : netInUnits; // a short position is bought minus sold < 0
        int heldLots = (int)(units / lotSize);

        if (units > 0 && heldLots == 0)
        {
            Console.Error.WriteLine(
                $"MOTILAL {verb} NOT SENT: the position book shows {netUnits.Value} in {option.Name}, which is less than one lot ({lotSize}). " +
                "If your account reports positions in lots, set Motilal:PositionInLots to true. " +
                "Check your Motilal positions and square off manually NOW if needed.");
            return false;
        }

        int lots = Math.Min(heldLots, wanted);
        if (lots <= 0)
        {
            Console.WriteLine($"Motilal: no open {(_openedShort ? "short " : "")}quantity in {option.Name} (the {opened} was not filled), so there is nothing to {(buy ? "buy back" : "sell")}.");
            ClearPosition();
            return true;
        }

        Console.WriteLine($"Motilal: {verb} {option.Name} x {lots} lot(s) = {lots * lotSize} qty{PartText(part)} ({PriceText(limitPrice)}).");
        (MotilalReply close, string? orderId) = await _client.PlaceOrderAsync(option.ScripCode, buy, lots, limitPrice);
        if (!close.Ok)
        {
            Console.Error.WriteLine($"MOTILAL {verb} FAILED for {option.Name}: {close.Describe()}");
            Console.Error.WriteLine("Check your Motilal positions and square off manually NOW if needed.");
            return false;
        }

        Console.WriteLine($"Motilal: {verb.ToLowerInvariant()} order accepted (order id {orderId ?? "?"}).");

        // What is left is what the account holds (never more than this run opened) minus what was just closed.
        Remaining(Math.Max(0, Math.Min(heldLots, _openLots) - lots));
        return true;
    }

    /// <summary>Position rows of other segments (cash shares can reuse small scrip codes) are not ours.</summary>
    private static bool IsFutOptRow(MotilalPosition row) =>
        row.Exchange.Length == 0 ||
        row.Exchange.Contains("FO", StringComparison.OrdinalIgnoreCase) ||
        row.Exchange.Contains("FNO", StringComparison.OrdinalIgnoreCase) ||
        row.Exchange.Contains("F&O", StringComparison.OrdinalIgnoreCase);

    private int LotSizeOf(MotilalOption option) => option.MarketLot > 0 ? option.MarketLot : _fallbackLotSize;

    private static string PartText(ExitPart part) => part == ExitPart.Target ? " (target lots only)" : "";

    private static string PriceText(decimal limitPrice) => $"LIMIT {limitPrice.ToString("0.00", CultureInfo.InvariantCulture)}";

    /// <summary>Records what is still open after a closing order (in lots); nothing left means the position is closed.</summary>
    private void Remaining(int lots)
    {
        if (lots > 0)
        {
            _openLots = lots;
        }
        else
        {
            ClearPosition();
        }
    }

    private void ClearPosition()
    {
        _open = null;
        _openOrderId = null;
        _openLots = 0;
        _closedOut = true;
    }
}
