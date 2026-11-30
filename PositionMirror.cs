using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <param name="Placed">Orders sent during this poll (simulated ones, in a dry run).</param>
/// <param name="Failed">Orders that could not be built or sent during this poll.</param>
internal readonly record struct SyncReport(int Placed, int Failed);

/// <summary>
/// Compares the main account's open positions with a ledger of what was already copied (ExecutedPositionStore)
/// and places only the difference in the second account, whose ApiKey / AccessToken come from Sumit.json.
/// Call <see cref="SyncAsync"/> once per poll; the instance lives for the whole run.
///
/// What counts as "new":
///  - a contract the main account holds that was never copied: the whole quantity is sent;
///  - more quantity in the same direction than was copied so far: only the extra quantity is sent.
///
/// What is never sent: exits. If the main account reduces or closes a position the ledger is lowered (so a
/// later re-entry counts as new again) and a notice is printed, but the second account is left alone.
///
/// Safety rules:
///  - DryRun is on unless Sumit.json says "DryRun": false. A dry run keeps its own ledger file.
///  - The ledger is only updated after an order was accepted. An order that was rejected is not retried
///    automatically (it is retried after a restart, or when the main account's quantity changes again).
///    An order whose outcome is unknown (timeout, dropped connection) is NOT retried either, because it may have
///    gone through: it is recorded as copied and a warning says to check the second account's order book.
///  - A reduction or a disappearance in the main account only lowers the ledger after it has been seen on two
///    polls in a row, so one odd response can't make the next poll re-send a position.
///  - A position without a scrip code gets one looked up from its trading symbol (ScripCodeLookup).
///  - A position that can't be turned into a complete order (no live price, no product type, odd quantity...)
///    is skipped and the reason is printed once; nothing is guessed.
/// </summary>
internal sealed class PositionMirror : IDisposable
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string[] IndexUnderlyings =
        { "NIFTY", "BANKNIFTY", "FINNIFTY", "MIDCPNIFTY", "SENSEX", "BANKEX" };

    /// <summary>Sharekhan API root, used only to download the scrip master (see FetchMasterAsync).</summary>
    internal static string ApiRoot = "https://api.sharekhan.com/skapi/services";

    /// <summary>How long to wait before looking a scrip code up again after a failed lookup.</summary>
    private static readonly TimeSpan LookupRetryDelay = TimeSpan.FromSeconds(30);

    private enum SendOutcome { Placed, Rejected, Unknown }

    private readonly FollowerAccount _follower;
    private readonly SharekhanOptions _followerOptions;
    private readonly HttpClient _http;
    private readonly SharekhanApiClient _api;
    private readonly ScripCodeLookup _scripCodes;
    private readonly ExecutedPositionStore _ledger;

    // Everything below is in-memory bookkeeping for the current run, keyed by ExecutedPositionStore.KeyOf.
    private readonly Dictionary<string, (decimal Target, int Seen)> _lowering = new();
    private readonly Dictionary<string, decimal> _suspended = new();
    private readonly Dictionary<string, string> _lastMessage = new();
    private readonly Dictionary<string, string> _scripCodeCache = new();
    private readonly Dictionary<string, DateTime> _lookupNotBefore = new();
    private readonly HashSet<string> _printedProblems = new();
    private bool _firstSyncDone;

    /// <exception cref="InvalidOperationException">The second account is the same as the main one.</exception>
    /// <exception cref="FormatException">The ledger file exists for today but can't be read.</exception>
    public PositionMirror(FollowerAccount follower, string mainCustomerId, string mainAccessToken)
    {
        // ---- Never trade the same account twice ---------------------------------------------------------
        if (follower.CustomerId == mainCustomerId || follower.AccessToken == mainAccessToken)
        {
            throw new InvalidOperationException(
                "Sumit.json points at the same account as the main login (same customer ID or access token). " +
                "Nothing would be mirrored.");
        }

        _follower = follower;
        _ledger = new ExecutedPositionStore(Directory.GetCurrentDirectory(), mainCustomerId, follower.CustomerId, follower.DryRun);

        // The second account gets its own options, its own client and its own HttpClient, so its key and
        // token can never leak into (or be overwritten by) the main account's client.
        _followerOptions = SharekhanOptions.Load();
        _followerOptions.ApiKey = follower.ApiKey;
        _followerOptions.AccessToken = follower.AccessToken;

        // 60s because the scrip master download is a large response.
        HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
        _http = http;
        _api = new SharekhanApiClient(_followerOptions, http, follower.AccessToken);
        _scripCodes = new ScripCodeLookup(exchange => FetchMasterAsync(http, follower, exchange));
    }

    /// <summary>Where the ledger lives and what it held at start-up, for the start-up banner.</summary>
    public string LedgerSummary =>
        $"{_ledger.FilePath} ({(_ledger.StartedFresh ? "new for today" : $"{_ledger.Count} position(s) already copied")})";

    /// <summary>Positions in the ledger (copied and still open in the main account).</summary>
    public int TrackedCount => _ledger.Count;

    /// <summary>Open positions seen in the main account at the last poll that could be read.</summary>
    public int OpenCount { get; private set; }

    public static string Stamp() => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public void Dispose() => _http.Dispose();

    /// <summary>One poll: compare the main account's positions body with the ledger and send what is new.</summary>
    public async Task<SyncReport> SyncAsync(string mainPositionsBody, CancellationToken ct)
    {
        PositionScan scan;
        try
        {
            scan = PositionReader.Scan(mainPositionsBody);
        }
        catch (FormatException ex)
        {
            WarnOnce("read", $"Couldn't read the main account's positions: {ex.Message}");
            return default;
        }

        ClearWarning("read");

        bool fullyRead = scan.Problems.Count == 0;
        if (fullyRead)
        {
            _printedProblems.Clear();
        }

        foreach (string problem in scan.Problems)
        {
            if (_printedProblems.Add(problem))
            {
                Console.Error.WriteLine($"  [{Stamp()}] {problem}");
            }
        }

        // One entry per contract + product type. A contract listed twice can't be trusted, so it is left alone.
        var current = new Dictionary<string, OpenPosition>();
        var seen = new HashSet<string>();
        foreach (OpenPosition p in scan.Open)
        {
            string key = ExecutedPositionStore.KeyOf(p);
            if (!seen.Add(key))
            {
                current.Remove(key);
                WarnOnce("dup:" + key,
                    $"{p.Describe}: the main account's response lists this contract more than once, so it is skipped.");
                continue;
            }

            current[key] = p;
        }

        OpenCount = seen.Count;

        // ---- First poll of a day: don't blindly copy what was already open before the ledger existed ------
        if (!_firstSyncDone)
        {
            _firstSyncDone = true;
            if (_ledger.StartedFresh)
            {
                if (current.Count > 0 && !AskToCopyExisting(current.Values))
                {
                    foreach ((string key, OpenPosition p) in current)
                    {
                        _ledger.Set(key, p.NetQty);
                    }
                }

                _ledger.Save(); // creates today's file even when nothing is open yet
            }
        }

        // ---- Work out what is new ------------------------------------------------------------------------
        var actions = new List<(string Key, OpenPosition Position, decimal Previous, decimal Delta)>();

        foreach ((string key, OpenPosition position) in current)
        {
            decimal previous = _ledger.Get(key);
            decimal now = position.NetQty;

            if (_suspended.TryGetValue(key, out decimal stuckAt))
            {
                if (stuckAt == now)
                {
                    continue; // already reported; waits until the main account's quantity changes
                }

                _suspended.Remove(key);
            }

            if (now == previous)
            {
                _lowering.Remove(key);
                continue;
            }

            bool sameSide = previous == 0m || Math.Sign(previous) == Math.Sign(now);
            if (sameSide && Math.Abs(now) > Math.Abs(previous))
            {
                _lowering.Remove(key);
                actions.Add((key, position, previous, now - previous));
                continue;
            }

            // The main account reduced the position or turned it around. Exits are never copied; the ledger
            // follows once the new quantity has been seen twice in a row.
            if (!ConfirmLowering(key, now))
            {
                continue;
            }

            Console.WriteLine(sameSide
                ? $"  [{Stamp()}] Main account reduced {position.Describe}: {previous} -> {now}. Exits are not copied; second account left as is."
                : $"  [{Stamp()}] Main account turned {position.Describe} around: {previous} -> {now}. Not copied; check the second account by hand.");
            _ledger.Set(key, now);
        }

        // Positions that vanished from the main account (squared off). Only trusted when every record was read.
        if (fullyRead)
        {
            foreach (string key in _ledger.Keys.ToList())
            {
                if (seen.Contains(key) || !ConfirmLowering(key, 0m))
                {
                    continue;
                }

                Console.WriteLine(
                    $"  [{Stamp()}] {key.Replace('|', ' ')} (copied qty {_ledger.Get(key)}) is no longer open in the main account. " +
                    "Exits are not copied; second account left as is.");
                _ledger.Remove(key);
                _suspended.Remove(key);
                ClearWarning(key);
            }
        }

        if (actions.Count == 0)
        {
            return default;
        }

        // ---- Send ----------------------------------------------------------------------------------------
        if (_follower.IsTokenExpired)
        {
            bool firstReport = WarnOnce("token",
                $"The AccessToken in {_follower.SourcePath} expired at {_follower.TokenExpiry:yyyy-MM-dd HH:mm zzz}. " +
                $"Put a fresh token in Sumit.json (Sharekhan tokens last one trading day). {actions.Count} new trade(s) NOT mirrored.");
            return new SyncReport(0, firstReport ? actions.Count : 0);
        }

        ClearWarning("token");

        int placed = 0, failed = 0;

        foreach ((string key, OpenPosition position, decimal previous, decimal delta) in actions)
        {
            ct.ThrowIfCancellationRequested();

            string label = $"{(delta > 0 ? "BUY" : "SELL")} {Math.Abs(delta)} x {position.Describe}";
            OpenPosition toSend = position with { NetQty = delta };

            string? resolvedCode = null;
            if (NeedsScripCode(position))
            {
                if (_lookupNotBefore.TryGetValue(key, out DateTime notBefore) && DateTime.UtcNow < notBefore)
                {
                    continue; // a recent lookup failed; waiting before asking again
                }

                (string? code, string why) = await TryGetScripCodeAsync(key, position);
                if (code is null)
                {
                    _lookupNotBefore[key] = DateTime.UtcNow + LookupRetryDelay;
                    if (WarnOnce(key, $"{label}: not mirrored - no scrip code ({why}). Looking again in {LookupRetryDelay.TotalSeconds:0} s."))
                    {
                        failed++; // each distinct problem counts once, not once per retry
                    }

                    continue;
                }

                _lookupNotBefore.Remove(key);
                resolvedCode = code;
            }

            if (!TryBuildOrder(toSend, _follower, resolvedCode, out Dictionary<string, object> body, out string problem))
            {
                // Tried again on the next poll; each distinct problem is printed and counted once.
                if (WarnOnce(key, $"{label}: not mirrored - {problem}"))
                {
                    failed++;
                }

                continue;
            }

            ClearWarning(key);
            Console.WriteLine($"  [{Stamp()}] NEW {label} (main account {previous} -> {position.NetQty}):");

            switch (await SendAsync(toSend, body))
            {
                case SendOutcome.Placed:
                    placed++;
                    _ledger.Set(key, position.NetQty);
                    break;

                case SendOutcome.Unknown:
                    // May have gone through, so it must not be sent again. Recorded as copied; needs a human check.
                    failed++;
                    _ledger.Set(key, position.NetQty);
                    Console.Error.WriteLine(
                        $"  [{Stamp()}] WARNING: outcome of '{label}' is unknown. It is NOT retried. " +
                        "Check the second account's order book and place it by hand if it is missing.");
                    break;

                default: // Rejected
                    failed++;
                    _suspended[key] = position.NetQty;
                    Console.Error.WriteLine(
                        $"  [{Stamp()}] '{label}' was not accepted and is not retried automatically. " +
                        "It is tried again after a restart, or when the main account's quantity changes.");
                    break;
            }
        }

        return new SyncReport(placed, failed);
    }

    /// <summary>
    /// True once the same lower quantity (0 = gone) has been seen on two polls in a row.
    /// </summary>
    private bool ConfirmLowering(string key, decimal target)
    {
        int count = _lowering.TryGetValue(key, out (decimal Target, int Seen) state) && state.Target == target
            ? state.Seen + 1
            : 1;

        if (count >= 2)
        {
            _lowering.Remove(key);
            return true;
        }

        _lowering[key] = (target, count);
        return false;
    }

    /// <summary>Prints a message unless the same message was already printed for this key.</summary>
    /// <returns>true when the message was printed, false when it was a repeat.</returns>
    private bool WarnOnce(string key, string message)
    {
        if (_lastMessage.TryGetValue(key, out string? last) && last == message)
        {
            return false;
        }

        _lastMessage[key] = message;
        Console.Error.WriteLine($"  [{Stamp()}] {message}");
        return true;
    }

    private void ClearWarning(string key) => _lastMessage.Remove(key);

    /// <returns>true = copy the positions that were open before today's ledger existed.</returns>
    private bool AskToCopyExisting(IEnumerable<OpenPosition> positions)
    {
        List<OpenPosition> list = positions.ToList();

        Console.WriteLine();
        Console.WriteLine($"No ledger for today yet ({_ledger.FilePath}), and the main account already holds {list.Count} open position(s):");
        foreach (OpenPosition p in list)
        {
            Console.WriteLine($"  {(p.IsBuy ? "BUY" : "SELL")} {p.AbsQty} x {p.Describe} ({p.ProductType})");
        }

        Console.WriteLine(_follower.DryRun
            ? "(Dry run: no real order is sent either way.)"
            : "LIVE mode: answering y sends real orders for all of them.");
        Console.Write(
            "Copy them to the second account now?  y = yes, place orders for all of them;  " +
            "n = no, count them as already copied and follow only NEW trades  [n]: ");

        string? answer = Console.ReadLine()?.Trim();
        bool copy = answer is not null && answer.StartsWith("y", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine(copy
            ? "OK - copying them now."
            : "OK - they count as already copied; only new trades and added quantity will be copied.");
        return copy;
    }

    private static bool NeedsScripCode(OpenPosition p) =>
        string.IsNullOrWhiteSpace(p.ScripCode) || p.ScripCode == "0";

    /// <summary>Scrip code for a position whose own record has none: scrip master first, then OrderPlacer's lookup.</summary>
    private async Task<(string? Code, string Why)> TryGetScripCodeAsync(string key, OpenPosition p)
    {
        if (_scripCodeCache.TryGetValue(key, out string? cached))
        {
            return (cached, "");
        }

        string why;
        string? code;
        try
        {
            (code, why) = await ResolveScripCodeAsync(_scripCodes, p);
            if (code is null)
            {
                code = await OrderPlacer.GetScripCodeAsync(
                    _http, _followerOptions.ApiKey, _followerOptions.AccessToken, p.Exchange, p.TradingSymbol);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException or JsonException)
        {
            return (null, $"the lookup failed: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return (null, why);
        }

        _scripCodeCache[key] = code;
        return (code, "");
    }

    /// <summary>Looks the scrip code up from the position's trading symbol (plus expiry / strike / CE-PE for derivatives).</summary>
    private static Task<(string? Code, string Problem)> ResolveScripCodeAsync(ScripCodeLookup lookup, OpenPosition p)
    {
        bool derivative = p.OptionType is not null || p.Expiry is not null;
        string? exchange = p.Exchange ?? (derivative ? InstrumentKey.NseFno.ToString() : null);
        if (exchange is null)
        {
            return Task.FromResult<(string?, string)>((null, "the position has no scrip code and no exchange to look it up in."));
        }

        DateTime? expiry = null;
        if (p.Expiry is not null)
        {
            if (!ScripCodeLookup.TryParseExpiry(p.Expiry, out DateTime parsed))
            {
                return Task.FromResult<(string?, string)>((null, $"couldn't read the expiry '{p.Expiry}' to look the scrip code up."));
            }

            expiry = parsed;
        }

        return lookup.GetScripCodeAsync(p.TradingSymbol, exchange, p.OptionType, p.Strike, expiry);
    }

    /// <summary>
    /// GET /master/{exchange} with the second account's key and token. If your SharekhanApiClient already has a
    /// scrip-master call, call that here instead; this is the only place that talks to the master endpoint.
    /// </summary>
    private static async Task<ApiResult> FetchMasterAsync(HttpClient http, FollowerAccount follower, string exchange)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiRoot}/master/{Uri.EscapeDataString(exchange)}");
        request.Headers.TryAddWithoutValidation("api-key", follower.ApiKey);
        request.Headers.TryAddWithoutValidation("access-token", follower.AccessToken);

        using HttpResponseMessage response = await http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        return new ApiResult((int)response.StatusCode, response.IsSuccessStatusCode, body);
    }

    /// <summary>
    /// Builds the order for <paramref name="p"/>, whose NetQty is the quantity to send (positive = buy, negative = sell).
    /// <paramref name="resolvedScripCode"/> is used when the position's own record has no usable scrip code.
    /// </summary>
    private static bool TryBuildOrder(
        OpenPosition p, FollowerAccount follower, string? resolvedScripCode,
        out Dictionary<string, object> body, out string problem)
    {
        body = new Dictionary<string, object>();
        problem = "";

        // Option symbols look like "NIFTY 01Dec2026 CE 26100": expiry, option type and strike are read from there.
        bool derivative = p.OptionType is not null || p.Expiry is not null ||
                          p.TradingSymbol.Contains(" CE ", StringComparison.OrdinalIgnoreCase) ||
                          p.TradingSymbol.Contains(" PE ", StringComparison.OrdinalIgnoreCase);

        if (p.AbsQty != decimal.Truncate(p.AbsQty))
        {
            problem = $"quantity {p.NetQty} is not a whole number.";
            return false;
        }

        string? codeText = NeedsScripCode(p) ? resolvedScripCode : p.ScripCode;
        if (!int.TryParse(codeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int scripCode) || scripCode == 0)
        {
            problem = $"scrip code '{codeText}' is not a usable number.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(p.ProductType))
        {
            problem = "the position has no product type, so the order would be a guess.";
            return false;
        }

        if (p.Ltp is not > 0)
        {
            problem = "the positions response has no live price (LTP) to price the order from.";
            return false;
        }

        if (p.Exchange is null && !derivative)
        {
            problem = "the position has no exchange.";
            return false;
        }

        string expiry = "";
        string optionType = "";
        string instrumentType = "";
        string strikePrice = "";
        if (derivative)
        {
            var contract = ParseContract(p.TradingSymbol); // "NIFTY 01Dec2026 CE 26100"
            if (contract is null)
            {
                problem = $"can't read expiry / option type / strike from the trading symbol '{p.TradingSymbol}'.";
                return false;
            }

            (instrumentType, optionType, strikePrice, expiry) = contract.Value;
        }

        // Marketable limit price on the 0.05 tick grid, same idea as OrderPlacer.
        decimal raw = p.IsBuy ? p.Ltp.Value + follower.LimitBuffer : p.Ltp.Value - follower.LimitBuffer;
        decimal price = Math.Max(0.05m, Math.Round(raw / 0.05m, MidpointRounding.AwayFromZero) * 0.05m);
        string tradingSymbol = p.TradingSymbol.Contains(' ') ? p.TradingSymbol.Split(' ')[0] : p.TradingSymbol;

        body = new Dictionary<string, object>
        {
            ["customerId"] = follower.CustomerId,
            ["scripCode"] = scripCode,
            ["tradingSymbol"] = tradingSymbol,
            ["exchange"] = (object?)p.Exchange ?? InstrumentKey.NseFno,
            ["transactionType"] = p.IsBuy ? "B" : "S",
            ["quantity"] = (int)p.AbsQty,
            ["disclosedQty"] = 0,
            ["price"] = price.ToString("F2", CultureInfo.InvariantCulture),
            ["triggerPrice"] = "0",
            ["rmsCode"] = follower.RmsCode,
            ["afterHour"] = "N",
            ["orderType"] = "NORMAL",
            ["channelUser"] = follower.CustomerId,
            ["validity"] = "GFD",
            ["requestType"] = "NEW",
            ["productType"] = p.ProductType
        };

        if (derivative)
        {
            body["instrumentType"] = instrumentType;
            body["strikePrice"] = strikePrice;
            body["expiry"] = expiry;
            body["optionType"] = optionType;
        }

        return true;
    }

    /// <summary>OI / OS = option on index / stock, FI / FS = future on index / stock. Used only when the position has none.</summary>
    private static string DeriveInstrumentType(OpenPosition p)
    {
        string symbol = p.TradingSymbol.ToUpperInvariant();
        bool index = IndexUnderlyings.Any(symbol.StartsWith);
        return p.OptionType is not null ? (index ? "OI" : "OS") : (index ? "FI" : "FS");
    }

    static (string InstrumentType, string OptionType, string StrikePrice, string Expiry)? ParseContract(string tradingSymbol)
    {
        // Expects the shape seen in the positions response: "NIFTY 01Dec2026 CE 26100"
        Match m = Regex.Match(
            tradingSymbol.Trim(),
            @"^(?<underlying>.+?)\s+(?<expiry>\d{1,2}[A-Za-z]{3}\d{2,4})\s+(?<type>CE|PE)\s+(?<strike>\d+(?:\.\d+)?)$",
            RegexOptions.IgnoreCase);

        if (!m.Success ||
            !DateTime.TryParseExact(m.Groups["expiry"].Value, new[] { "ddMMMyyyy", "dMMMyyyy", "ddMMMyy" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime expiry))
        {
            return null;   // not an option symbol we understand: don't guess
        }

        string[] indexUnderlyings = { "NIFTY", "BANKNIFTY", "FINNIFTY", "MIDCPNIFTY", "NIFTYNXT50", "SENSEX", "BANKEX" };
        bool isIndex = indexUnderlyings.Contains(m.Groups["underlying"].Value.Trim().ToUpperInvariant());

        return (
            InstrumentType: isIndex ? "OI" : "OS",                      // OI = option on index, OS = option on stock
            OptionType: m.Groups["type"].Value.ToUpperInvariant(),      // CE / PE
            StrikePrice: decimal.Parse(m.Groups["strike"].Value, CultureInfo.InvariantCulture)
                            .ToString("0.##", CultureInfo.InvariantCulture),
            Expiry: expiry.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
    }

    private async Task<SendOutcome> SendAsync(OpenPosition position, Dictionary<string, object> body)
    {
        if (_follower.DryRun)
        {
            Console.WriteLine($"  [DRY RUN] would send this order to the second account ({(position.IsBuy ? "BUY" : "SELL")}):");
            Console.WriteLine(JsonSerializer.Serialize(body, Pretty));
            return SendOutcome.Placed;
        }

        try
        {
            ApiResult result = await _api.PlaceOrderAsync(body);
            Console.WriteLine($"  Order response (HTTP {result.StatusCode}):");
            Console.WriteLine(ConsoleHelpers.PrettyJson(result.Body));
            return result.IsSuccess && !OrderPlacer.ReportsError(result.Body) ? SendOutcome.Placed : SendOutcome.Rejected;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"  Network error while placing the order: {ex.Message}");
            return SendOutcome.Unknown;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("  Placing the order timed out.");
            return SendOutcome.Unknown;
        }
    }
}