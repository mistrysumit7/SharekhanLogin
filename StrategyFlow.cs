using System.Collections.Concurrent;
using System.Runtime;
using System.Threading.Channels;

namespace SharekhanLogin;

/// <summary>
/// NIFTY options strategy over the WebSocket:
///   1. Load the NSE F&amp;O scrip master and take the nearest upcoming NIFTY expiry.
///   2. Subscribe to that expiry's CE/PE contracts for a few seconds and pick the CE and the PE whose premium is in
///      the PickMin-PickMax band (ShortPickMin-ShortPickMax when short selling).
///   3. Watch those two. Buy the first to cross up through EntryPrice. With ShortSell on it is mirrored: SELL the first to
///      cross down through ShortEntryPrice (or up to it with ShortEntryOnRise).
///   4. Once the entry is placed, drop the other option: the stream is re-opened with only that contract, and
///      only that position is followed until the target or the stop (a sell, or a buy-back when short selling).
/// </summary>
internal static class StrategyFlow
{
    private const string Feed = "ltp";
    private const int LargeSubscription = 400;

    public static async Task RunAsync(
        SharekhanOptions options, SharekhanApiClient api, string accessToken, string customerId,
        ZerodhaMirror? mirror = null, ZerodhaTickFeed? tickFeed = null, IReadOnlyList<IOrderMirror>? otherMirrors = null)
    {
        StrategySettings s = options.Strategy;

        // Every second account that repeats the orders (Zerodha first, then the others).
        var mirrors = new List<IOrderMirror>();
        if (mirror is not null)
        {
            mirrors.Add(mirror);
        }

        if (otherMirrors is not null)
        {
            mirrors.AddRange(otherMirrors);
        }

        // Backup prices from the Zerodha WebSocket, used only if the Sharekhan stream fails.
        tickFeed ??= mirror?.TickFeed;

        string? problem = s.Validate();
        if (problem is not null)
        {
            Console.Error.WriteLine($"Strategy settings problem: {problem}");
            return;
        }

        bool zerodhaStream = options.Zerodha.UseZerodhaWebSocket;
        if (zerodhaStream && tickFeed is null)
        {
            Console.Error.WriteLine(
                "Zerodha settings problem: UseZerodhaWebSocket is true, but the Zerodha WebSocket is not available. " +
                "Turn Zerodha on (Zerodha:Enabled) so it can sign in, or set UseZerodhaWebSocket to false.");
            return;
        }

        if (!s.PlaceSharekhanOrders && mirrors.Count == 0)
        {
            Console.Error.WriteLine(
                "Strategy settings problem: PlaceSharekhanOrders is false, but no mirror (Zerodha or Shoonya) is on, so no " +
                "order would be sent anywhere. Turn one on (Zerodha:Enabled / Shoonya:Enabled), or set PlaceSharekhanOrders to true.");
            return;
        }

        Console.WriteLine();
        Console.WriteLine($"{s.Underlying} options strategy ({(s.DryRun ? "DRY RUN - no orders will be sent" : "LIVE - real orders")})");
        Console.WriteLine($"  Pick   : nearest-expiry CE and PE with premium {s.PickLow}-{s.PickHigh}");
        if (s.ShortSell)
        {
            Console.WriteLine($"  Mode   : SHORT SELL - sell first, buy back later (a short option position needs margin)");
            Console.WriteLine($"  Enter  : sell the first one that {(s.ShortEntryOnRise ? "rises up to" : "falls down to")} {s.EntryLevel}");
        }
        else
        {
            Console.WriteLine($"  Enter  : buy the first one that rises to {s.EntryLevel}");
        }

        string closeVerb = s.ShortSell ? "buy back" : "sell";
        string beyond = s.ShortSell ? "above the lowest" : "below the highest";
        string never = s.ShortSell ? "never moves up, never above" : "never moves down, never below";
        string moved = s.ShortSell ? "fallen below" : "risen above";
        if (s.TrailingStop)
        {
            int trailing = s.Lots - s.TargetLots;
            if (trailing > 0)
            {
                Console.WriteLine($"  Exit   : {closeVerb} {s.TargetLots} of {s.Lots} lot(s) at {s.TargetLevel}; the other {trailing} have no target and exit at the trailing stop");
                Console.WriteLine($"  Stop   : {s.StopLevel} for all lots from the entry. After {s.TargetLevel} is reached the remaining lots use a trailing stop: {s.TrailingInitialPercent}% {beyond} price, plus {s.TrailingStepPercent}% for every {s.TrailingIntervalPoints} points the price has {moved} {s.EntryLevel}, up to {s.TrailingMaxPercent}% ({never} {s.StopLevel})");
            }
            else
            {
                Console.WriteLine($"  Exit   : {closeVerb} all {s.Lots} lot(s) at {s.TargetLevel} (1 lot is not split, so there is nothing left to trail)");
                Console.WriteLine($"  Stop   : {s.StopLevel}");
            }
        }
        else
        {
            Console.WriteLine($"  Exit   : {closeVerb} at {s.TargetLevel}, or at {s.StopLevel} if it {(s.ShortSell ? "rises" : "falls")} that far first");
        }

        Console.WriteLine($"  Size   : {s.Lots} lot(s) x {s.LotSize} = {s.Lots * s.LotSize} qty");
        if (!s.PlaceSharekhanOrders)
        {
            Console.WriteLine("  Orders : Sharekhan orders are OFF (PlaceSharekhanOrders = false); trades go to " + string.Join(" and ", mirrors.Select(m => m.Name)) + " only");
        }

        foreach (IOrderMirror m in mirrors)
        {
            Console.WriteLine($"  {(s.PlaceSharekhanOrders ? "Mirror" : "Trade ")} : {m.Describe()}");
        }

        if (zerodhaStream)
        {
            Console.WriteLine("  Prices : Zerodha WebSocket only (UseZerodhaWebSocket = true); the Sharekhan stream is not opened");
        }
        else if (tickFeed is not null)
        {
            Console.WriteLine("  Prices : Sharekhan WebSocket; the Zerodha WebSocket takes over if it fails");
        }

        if (!s.DryRun)
        {
            Console.Write("LIVE mode: real orders will be sent. Type y to continue: ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.Ordinal))
            {
                Console.WriteLine("Cancelled.");
                return;
            }
        }

        List<OptionContract>? contracts = await LoadContractsAsync(api, s);
        if (contracts is null)
        {
            return;
        }

        using var userCts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            userCts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            Dictionary<string, decimal> picked = new();
            (List<OptionContract> chosen, bool onZerodha) =
                await ScanAsync(options, accessToken, contracts, picked, tickFeed, zerodhaStream, userCts.Token);
            if (chosen.Count == 0 || userCts.IsCancellationRequested)
            {
                return;
            }

            // Let each mirror look up its own contract details now, so nothing has to be looked up when an order is due.
            await Task.WhenAll(mirrors.Select(m => m.PrepareAsync(chosen)));

            // If the prices come from Zerodha (chosen, or because Sharekhan gave none in the scan), the watch starts on
            // Zerodha straight away. Otherwise let the server release the Sharekhan scan connection before opening the
            // next one (some servers allow only one connection per access token and close the newer one while the
            // older is still closing).
            if (!onZerodha)
            {
                Console.WriteLine("Opening a fresh connection for the picked contracts in 3s...");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), userCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            await WatchAsync(options, api, accessToken, customerId, chosen, picked, userCts, mirrors, tickFeed, onZerodha, zerodhaStream);
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task<List<OptionContract>?> LoadContractsAsync(SharekhanApiClient api, StrategySettings s)
    {
        Console.WriteLine();

        DateTime today = DateTime.UtcNow.AddHours(5.5).Date; // IST calendar day
        string cacheName = $"sharekhan_FNO_{s.Underlying.ToUpperInvariant()}";

        // A list saved earlier today is used as it is: no download.
        List<OptionContract>? all = s.UseContractCache ? ContractCache.TryLoad<OptionContract>(cacheName) : null;
        if (all is not null)
        {
            Console.WriteLine($"Using today's saved {s.Underlying} contract list ({all.Count} contracts) from {ContractCache.PathFor(cacheName)}; not downloading the NSE F&O scrip master again.");
        }

        try
        {
            if (all is null)
            {
                Console.WriteLine("Downloading the NSE F&O scrip master...");
                ApiResult result = await api.GetMasterAsync(InstrumentKey.NseFno);
                if (!result.IsSuccess)
                {
                    string preview = result.Body.Length <= 300 ? result.Body : result.Body[..300] + "...";
                    Console.Error.WriteLine($"F&O scrip master request failed (HTTP {result.StatusCode}): {preview}");
                    return null;
                }

                all = OptionMaster.Parse(result.Body, s.Underlying);

                // Only the contracts that have not expired are worth keeping for the rest of the day.
                if (s.UseContractCache)
                {
                    ContractCache.Save(cacheName, all.Where(c => c.Expiry >= today).ToList());
                }
            }
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Network error while downloading the F&O scrip master: {ex.Message}");
            return null;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("Downloading the F&O scrip master timed out.");
            return null;
        }

        List<OptionContract> upcoming = all.Where(c => c.Expiry >= today).ToList();
        if (upcoming.Count == 0)
        {
            Console.Error.WriteLine($"No upcoming {s.Underlying} option expiry found in the master.");
            return null;
        }

        DateTime expiry = upcoming.Min(c => c.Expiry);
        List<OptionContract> contracts = upcoming
            .Where(c => c.Expiry == expiry)
            .Where(c => s.StrikeFrom is null || c.Strike >= s.StrikeFrom.Value)
            .Where(c => s.StrikeTo is null || c.Strike <= s.StrikeTo.Value)
            .DistinctBy(c => c.Code)
            .ToList();

        Console.WriteLine($"Nearest expiry: {expiry:dd-MMM-yyyy}, {contracts.Count} contracts " +
                          $"({contracts.Count(c => c.Type == "CE")} CE / {contracts.Count(c => c.Type == "PE")} PE).");

        if (contracts.Count == 0)
        {
            Console.Error.WriteLine("The StrikeFrom/StrikeTo window left no contracts.");
            return null;
        }

        if (contracts.Count > LargeSubscription && s.StrikeFrom is null && s.StrikeTo is null)
        {
            Console.WriteLine("Note: that is a large subscription. Set StrikeFrom / StrikeTo to narrow it if the scan is slow.");
        }

        return contracts;
    }

    /// <summary>
    /// Listens to every contract for ScanSeconds and returns the CE and PE nearest the middle of the band.
    /// If the Sharekhan stream fails, or delivers no price at all, and a Zerodha feed exists, the scan is repeated on
    /// Zerodha's WebSocket. OnZerodha then tells the caller to start watching on Zerodha as well. With
    /// <paramref name="zerodhaOnly"/> (UseZerodhaWebSocket) the scan is done on Zerodha from the start and Sharekhan's
    /// stream is never opened.
    /// </summary>
    private static async Task<(List<OptionContract> Chosen, bool OnZerodha)> ScanAsync(
        SharekhanOptions options,
        string accessToken,
        List<OptionContract> contracts,
        Dictionary<string, decimal> picked,
        ZerodhaTickFeed? tickFeed,
        bool zerodhaOnly,
        CancellationToken userToken)
    {
        StrategySettings s = options.Strategy;
        Dictionary<string, OptionContract> byCode = contracts.ToDictionary(c => c.Code);
        var latest = new ConcurrentDictionary<string, decimal>();
        int unmatched = 0;
        int received = 0;
        string? firstRaw = null;
        bool onZerodha = false;

        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        scanCts.CancelAfter(TimeSpan.FromSeconds(s.ScanSeconds));

        Console.WriteLine($"Scanning prices for {s.ScanSeconds}s to find premiums in {s.PickLow}-{s.PickHigh}...");

        string? failure = null;

        if (!zerodhaOnly)
        {
            // With a Zerodha backup, give up on Sharekhan sooner, so the switch comes within seconds.
            var stream = tickFeed is null
                ? new SharekhanStreamClient(options, accessToken)
                : new SharekhanStreamClient(options, accessToken)
                { MaxReconnectAttempts = options.Zerodha.FeedSwitchAfterFailures };

            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(scanCts.Token);
            try
            {
                Task running = stream.RunAsync(
                    contracts.Select(c => c.Key).ToList(),
                    Feed,
                    message =>
                    {
                        if (message.Trim().Equals("pong", StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        Interlocked.Increment(ref received);
                        firstRaw ??= message;

                        foreach (Tick tick in TickParser.Parse(message))
                        {
                            string? code = tick.ResolvedCode;
                            if (code is not null && byCode.ContainsKey(code))
                            {
                                latest[code] = tick.Ltp;
                            }
                            else
                            {
                                Interlocked.Increment(ref unmatched);
                            }
                        }
                    },
                    OnStatus,
                    streamCts.Token);

                int silenceSeconds = options.Zerodha.FeedSilenceSeconds;
                if (tickFeed is not null && silenceSeconds > 0 && silenceSeconds < s.ScanSeconds)
                {
                    // Connected but not one price after a few seconds: do not wait out the whole scan for Sharekhan.
                    await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(silenceSeconds), streamCts.Token));
                    if (!running.IsCompleted && Volatile.Read(ref received) == 0)
                    {
                        failure = $"No prices arrived for {silenceSeconds}s.";
                        streamCts.Cancel();
                    }
                }

                await running;
            }
            catch (InvalidOperationException ex) when (tickFeed is not null && !userToken.IsCancellationRequested)
            {
                failure = ex.Message; // the Sharekhan stream gave up
            }
        }

        if (userToken.IsCancellationRequested)
        {
            Console.WriteLine("Stopped.");
            return (new List<OptionContract>(), false);
        }

        if (tickFeed is not null && (zerodhaOnly || failure is not null || received == 0))
        {
            onZerodha = true;
            if (zerodhaOnly)
            {
                Console.WriteLine("Scanning with the Zerodha WebSocket (UseZerodhaWebSocket = true)...");
            }
            else
            {
                Console.Error.WriteLine(failure is not null
                    ? $"Sharekhan stream failed during the scan: {failure}"
                    : $"The Sharekhan stream sent no prices in {s.ScanSeconds}s.");
                Console.WriteLine("Scanning with the Zerodha WebSocket instead...");
            }

            int zerodhaTicks = 0;
            using var zerodhaCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);

            // Generous cap while connecting; the real ScanSeconds window starts once Zerodha has been subscribed.
            zerodhaCts.CancelAfter(TimeSpan.FromSeconds(s.ScanSeconds + 30));

            try
            {
                await tickFeed.RunAsync(
                    contracts,
                    (code, ltp) =>
                    {
                        Interlocked.Increment(ref zerodhaTicks);
                        latest[code] = ltp;
                    },
                    OnBackupStatus,
                    zerodhaCts.Token,
                    onSubscribed: () => zerodhaCts.CancelAfter(TimeSpan.FromSeconds(s.ScanSeconds)));
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine(ex.Message);
            }

            received += zerodhaTicks;

            if (userToken.IsCancellationRequested)
            {
                Console.WriteLine("Stopped.");
                return (new List<OptionContract>(), false);
            }
        }

        Console.WriteLine($"Scan finished: {latest.Count} of {contracts.Count} contracts priced ({received} messages).");

        if (latest.IsEmpty)
        {
            if (received > 0)
            {
                Console.Error.WriteLine("Messages arrived but no price/scrip code could be read from them. First message:");
                Console.Error.WriteLine(firstRaw);
                Console.Error.WriteLine("Adjust the field names in TickParser.cs to match.");
            }
            else
            {
                Console.Error.WriteLine("No data received. NSE F&O trades Monday to Friday, 09:15-15:30 IST.");
            }

            return (new List<OptionContract>(), onZerodha);
        }

        if (unmatched > 0)
        {
            Console.WriteLine($"({unmatched} ticks could not be matched to a contract and were ignored.)");
        }

        decimal middle = (s.PickLow + s.PickHigh) / 2m;

        OptionContract? Pick(string type) => contracts
            .Where(c => c.Type == type && latest.TryGetValue(c.Code, out decimal p) && p >= s.PickLow && p <= s.PickHigh)
            .OrderBy(c => Math.Abs(latest[c.Code] - middle))
            .FirstOrDefault();

        var chosen = new List<OptionContract>();
        foreach (string type in new[] { "CE", "PE" })
        {
            OptionContract? pick = Pick(type);
            if (pick is null)
            {
                Console.WriteLine($"No {type} with a premium in {s.PickLow}-{s.PickHigh} was seen.");
                continue;
            }

            picked[pick.Code] = latest[pick.Code];
            chosen.Add(pick);
            Console.WriteLine($"  Picked {type}: {pick.TradingSymbol} (strike {pick.Strike}, key {pick.Key}) at {latest[pick.Code]}");
        }

        if (chosen.Count == 1)
        {
            Console.WriteLine("Only one side qualified; the strategy will watch just that one.");
        }
        else if (chosen.Count == 0)
        {
            Console.WriteLine("Nothing qualified. Try again when prices move, or widen the band.");
        }

        return (chosen, onZerodha);
    }

    private static async Task WatchAsync(
        SharekhanOptions options,
        SharekhanApiClient api,
        string accessToken,
        string customerId,
        List<OptionContract> chosen,
        Dictionary<string, decimal> startPrices,
        CancellationTokenSource userCts,
        IReadOnlyList<IOrderMirror> mirrors,
        ZerodhaTickFeed? tickFeed,
        bool startOnZerodha = false,
        bool zerodhaChosen = false)
    {
        StrategySettings s = options.Strategy;
        Dictionary<string, OptionContract> byCode = chosen.ToDictionary(c => c.Code);
        var engine = new StrategyEngine(s, startPrices);
        var orders = new OrderPlacer(api, s, customerId, mirrors);
        var channel = Channel.CreateUnbounded<(string Code, decimal Ltp, long Seq)>();

        // The number of the newest price queued for each option, so the screen can skip stale prices of an option
        // without ever skipping the other option.
        var newestSeq = new ConcurrentDictionary<string, long>();
        long seq = 0;
        long lastTickTicks = DateTime.UtcNow.Ticks;
        DateTime lastWarning = DateTime.MinValue;

        // Sharekhan messages since its stream was last (re)started, to notice a stream that connects but stays silent.
        int sharekhanMessages = 0;
        long sharekhanStartedTicks = DateTime.UtcNow.Ticks;
        TimeSpan silenceLimit = TimeSpan.FromSeconds(options.Zerodha.FeedSilenceSeconds);

        // Set the moment a buy is placed: from then on every other option is ignored, and the stream is re-opened
        // with only that contract.
        string?[] onlyCode = new string?[1];
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token);

        // A price from either broker ends up here, under Sharekhan's scrip code.
        void OnPrice(string code, decimal ltp)
        {
            string? only = Volatile.Read(ref onlyCode[0]);

            if (!byCode.ContainsKey(code) || (only is not null && code != only))
            {
                return;
            }

            Interlocked.Exchange(ref lastTickTicks, DateTime.UtcNow.Ticks);
            long number = Interlocked.Increment(ref seq);
            newestSeq[code] = number;
            channel.Writer.TryWrite((code, ltp, number));
        }

        void OnMessage(string message)
        {
            if (!message.Trim().Equals("pong", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sharekhanMessages);
            }

            foreach (Tick tick in TickParser.Parse(message))
            {
                string? code = tick.ResolvedCode;
                if (code is not null)
                {
                    OnPrice(code, tick.Ltp);
                }
            }
        }

        void OnEntered(string code)
        {
            Volatile.Write(ref onlyCode[0], code);
            entered.TrySetResult(code);
        }

        Task StartStream(IReadOnlyList<string> keys, CancellationToken token)
        {
            Interlocked.Exchange(ref sharekhanMessages, 0);
            Interlocked.Exchange(ref sharekhanStartedTicks, DateTime.UtcNow.Ticks);

            // With a Zerodha backup, give up on Sharekhan sooner, so the switch comes within seconds, not after ~30s.
            var client = tickFeed is null
                ? new SharekhanStreamClient(options, accessToken)
                : new SharekhanStreamClient(options, accessToken)
                { MaxReconnectAttempts = options.Zerodha.FeedSwitchAfterFailures };

            return client.RunAsync(keys, Feed, OnMessage, OnStatus, token);
        }

        // Zerodha was chosen as the price source (UseZerodhaWebSocket): nothing failed, so nothing to report.
        Task StartChosenZerodha(IReadOnlyList<OptionContract> following, CancellationToken token)
        {
            Console.WriteLine($"Streaming prices from the Zerodha WebSocket ({string.Join(", ", following.Select(c => c.TradingSymbol))}).");
            return tickFeed!.RunAsync(following, OnPrice, OnBackupStatus, token);
        }

        // Only called when tickFeed is not null. No cause means Sharekhan has already been reported as failed.
        Task SwitchToBackup(Exception? cause, IReadOnlyList<OptionContract> following, CancellationToken token)
        {
            if (cause is not null)
            {
                Console.Error.WriteLine($"Sharekhan stream failed: {cause.Message}");
            }

            Console.WriteLine(
                $"Switching to the Zerodha WebSocket for prices ({string.Join(", ", following.Select(c => c.TradingSymbol))}). " +
                "Orders still go through Sharekhan as before.");

            return tickFeed!.RunAsync(following, OnPrice, OnBackupStatus, token);
        }

        CancellationTokenSource streamCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);

        Console.WriteLine();
        Console.WriteLine("Watching... press Enter (or Ctrl+C) to stop.");

        bool switched = false;
        bool onBackup = startOnZerodha && tickFeed is not null; // true once prices come from Zerodha instead of Sharekhan

        // Zerodha is the chosen source, or the scan already found Sharekhan unusable: start on Zerodha.
        Task streaming = onBackup
            ? (zerodhaChosen
                ? StartChosenZerodha(chosen.ToArray(), streamCts.Token)
                : SwitchToBackup(null, chosen.ToArray(), streamCts.Token))
            : StartStream(chosen.Select(c => c.Key).ToList(), streamCts.Token);
        Task consumer = ConsumeAsync(channel.Reader, newestSeq, engine, byCode, orders, s, OnEntered, runCts.Token);

        // Hands the price feed over to Zerodha for whatever is being followed right now. Orders, exits and the
        // mirror are untouched. Only called when tickFeed is not null.
        async Task FailOverAsync(Exception cause)
        {
            OptionContract[] following = switched ? new[] { byCode[entered.Task.Result] } : chosen.ToArray();

            streamCts.Cancel();
            try
            {
                await streaming; // returns normally once cancelled
            }
            catch (Exception)
            {
                // It had already failed; the cause is known.
            }

            streamCts.Dispose();
            streamCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
            streaming = SwitchToBackup(cause, following, streamCts.Token);
            onBackup = true;
        }

        ConsoleHelpers.EnterPressed(); // drop any key presses typed earlier

        try
        {
            while (!consumer.IsCompleted)
            {
                if (ConsoleHelpers.EnterPressed())
                {
                    runCts.Cancel();
                }

                if (!switched && entered.Task.IsCompleted)
                {
                    // Buy placed: stop following the other option. Re-open the stream with only the bought contract.
                    switched = true;
                    OptionContract position = byCode[entered.Task.Result];
                    Console.WriteLine($"Buy placed in {position.TradingSymbol}. Dropping the other option; following {position.Key} only.");

                    if (onBackup)
                    {
                        // Prices already come from Zerodha and OnPrice now drops the other option; nothing to reconnect.
                        continue;
                    }

                    streamCts.Cancel();

                    Exception? sharekhanFailure = null;
                    try
                    {
                        await streaming; // returns normally once cancelled
                    }
                    catch (Exception ex) when (tickFeed is not null)
                    {
                        sharekhanFailure = ex; // it had already given up; Zerodha takes over below
                    }

                    streamCts.Dispose();

                    if (sharekhanFailure is not null)
                    {
                        streamCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                        streaming = SwitchToBackup(sharekhanFailure, new[] { position }, streamCts.Token);
                        onBackup = true;
                        continue;
                    }

                    // Give the server a moment to release the old connection before opening the new one.
                    await Task.Delay(TimeSpan.FromSeconds(2), runCts.Token);

                    streamCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                    streaming = StartStream(new List<string> { position.Key }, streamCts.Token);
                    continue;
                }

                if (streaming.IsCompleted)
                {
                    if (streaming.IsFaulted && !onBackup && tickFeed is not null && !runCts.IsCancellationRequested)
                    {
                        // The Sharekhan stream gave up (or crashed): carry on with Zerodha's prices.
                        await FailOverAsync(streaming.Exception!.GetBaseException());
                        continue;
                    }

                    break; // stopped by the user, or reconnecting failed (surfaced below)
                }

                if (!onBackup && tickFeed is not null && silenceLimit > TimeSpan.Zero && !runCts.IsCancellationRequested
                    && Volatile.Read(ref sharekhanMessages) == 0
                    && DateTime.UtcNow - new DateTime(Interlocked.Read(ref sharekhanStartedTicks), DateTimeKind.Utc) > silenceLimit)
                {
                    // Sharekhan is connected (or trying) but has not delivered a single price: treat it as failed.
                    await FailOverAsync(new InvalidOperationException(
                        $"No prices arrived from Sharekhan for {silenceLimit.TotalSeconds:0}s."));
                    continue;
                }

                TimeSpan quiet = DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastTickTicks), DateTimeKind.Utc);
                bool inPosition = engine.State is StrategyState.InPosition or StrategyState.Exiting;
                TimeSpan limit = inPosition ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(30);

                if (quiet > limit && DateTime.UtcNow - lastWarning > TimeSpan.FromSeconds(15))
                {
                    lastWarning = DateTime.UtcNow;
                    Console.Error.WriteLine(inPosition
                        ? $"WARNING: no price update for {quiet.TotalSeconds:0}s while in a position. The target and stop are NOT being checked. Watch the position yourself."
                        : $"Note: no price update for {quiet.TotalSeconds:0}s (quiet market, or the feed is not delivering).");
                }

                await Task.WhenAny(streaming, consumer, Task.Delay(200));
            }

            runCts.Cancel();
            await Task.WhenAll(streaming, consumer);
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user.
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message); // gave up reconnecting
        }
        finally
        {
            streamCts.Dispose();
        }

        Console.WriteLine("Stopped.");

        if (engine.State is StrategyState.Entering or StrategyState.InPosition or StrategyState.Exiting)
        {
            Console.Error.WriteLine(
                "WARNING: a position may still be open. Check your Sharekhan positions and order book and square off yourself if needed.");
        }
    }

    private static async Task ConsumeAsync(
        ChannelReader<(string Code, decimal Ltp, long Seq)> reader,
        ConcurrentDictionary<string, long> newestSeq,
        StrategyEngine engine,
        Dictionary<string, OptionContract> byCode,
        OrderPlacer orders,
        StrategySettings s,
        Action<string> onEntered,
        CancellationToken cancellationToken)
    {
        var lastShown = new Dictionary<string, decimal>();
        bool shortSell = s.ShortSell;

        try
        {
            await foreach (var (code, ltp, seq) in reader.ReadAllAsync(cancellationToken))
            {
                // Once a position is open, ignore anything queued for the other option.
                if (engine.EntryCode is not null && code != engine.EntryCode)
                {
                    continue;
                }

                OptionContract contract = byCode[code];

                // Every tick is still checked by the engine below; only the printing skips a backlog (for example
                // while an order request was in flight), so the screen shows the latest price, not old ones.
                // "Latest" is judged per option: prices of the two options often arrive back to back in one message,
                // and one option's price must never hide the other's.
                bool newest = !newestSeq.TryGetValue(code, out long latestSeq) || latestSeq == seq;
                if (newest && (!lastShown.TryGetValue(code, out decimal shown) || shown != ltp))
                {
                    lastShown[code] = ltp;
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {contract.TradingSymbol,-26}  {contract.Strike}  {contract.Type}  LTP {ltp}");
                }

                decimal stopBefore = engine.CurrentStop;
                Decision decision = engine.OnTick(code, ltp);

                // The trailing stop only ever moves in its protective direction (up, or down when short selling); say so each
                // time it does (not on the entry tick itself).
                if (engine.TrailingActive && decision != Decision.Enter && engine.State is StrategyState.InPosition or StrategyState.Exiting
                    && engine.IsTighter(engine.CurrentStop, stopBefore))
                {
                    Console.WriteLine(
                        $">>> TRAIL: {(shortSell ? "lowest" : "highest")} {engine.BestPrice} ({engine.TrailingSteps} step(s), {engine.TrailingPercent}%), stop {(shortSell ? "lowered" : "raised")} {stopBefore} -> {engine.CurrentStop}.");
                }

                switch (decision)
                {
                    case Decision.Enter:
                        Console.WriteLine(shortSell
                            ? $">>> ENTRY: {contract.TradingSymbol}  {contract.Strike}  {contract.Type} {(s.ShortEntryOnRise ? "rose" : "fell")} to {ltp} (trigger {s.EntryLevel}). Selling short."
                            : $">>> ENTRY: {contract.TradingSymbol}  {contract.Strike}  {contract.Type} rose to {ltp} (trigger {s.EntryLevel}). Buying.");

                        if (await orders.PlaceAsync(!shortSell, true, contract, s.EntryLevel))
                        {
                            engine.EntryPlaced(code);
                            onEntered(code);
                            Console.WriteLine("Entry order sent. Watching for the exit...");
                            if (s.TrailingStop)
                            {
                                Console.WriteLine($"Stop {s.StopLevel} is active; it starts trailing once the target {s.TargetLevel} is reached.");
                            }
                        }
                        else
                        {
                            engine.Abort();
                            Console.Error.WriteLine("Entry order failed; strategy stopped. Check your order book to be sure nothing was placed.");
                        }
                        break;

                    case Decision.ExitTargetPart:
                        Console.WriteLine(
                            $">>> TARGET: {contract.TradingSymbol}  {contract.Strike}  {contract.Type} at {ltp}, target {s.TargetLevel} reached. " +
                            $"{(shortSell ? "Buying back" : "Selling")} {s.TargetLots} of {s.Lots} lot(s); the other {s.Lots - s.TargetLots} stay open and the trailing stop starts now at {engine.TrailingStopLevel} ({(shortSell ? "lowest" : "highest")} {engine.BestPrice}, trailing {engine.TrailingPercent}%).");
                        if (await orders.PlaceAsync(shortSell, false, contract, s.TargetLevel, ExitPart.Target))
                        {
                            engine.TargetPartPlaced();
                            Console.WriteLine(
                                $"Target lots {(shortSell ? "bought back" : "sold")}. The remaining {s.Lots - s.TargetLots} lot(s) have no target now; they exit when the price {(shortSell ? "rises" : "falls")} to the trailing stop ({engine.CurrentStop} or {(shortSell ? "lower" : "higher")}).");
                        }
                        else
                        {
                            engine.ExitFailed();
                            Console.Error.WriteLine(engine.State == StrategyState.Done
                                ? "TARGET ORDER FAILED repeatedly. Square off manually NOW."
                                : "TARGET ORDER FAILED. Will retry on the next tick.");
                        }
                        break;

                    case Decision.ExitTarget:
                    case Decision.ExitStop:
                        decimal stopLevel = engine.CurrentStop;
                        string why = decision == Decision.ExitTarget
                            ? $"target {s.TargetLevel} reached"
                            : engine.TrailingActive && engine.IsTighter(stopLevel, s.StopLevel)
                                ? $"trailing stop {stopLevel} hit ({(shortSell ? "lowest" : "highest")} {engine.BestPrice}, {engine.TrailingPercent}%)"
                                : $"stop {s.StopLevel} hit";
                        Console.WriteLine($">>> EXIT: {contract.TradingSymbol}  {contract.Strike}  {contract.Type} at {ltp}, {why}. {(shortSell ? "Buying back" : "Selling")}{(engine.TargetBooked ? " the remaining lot(s)" : "")}.");
                        // Limit price reference: the target price for a target exit. For a stop exit of a bought position the fixed
                        // stop as before, or (trailing stop, after the target) the price that just printed, because a trailing stop
                        // sits close to the market. A short position's stop exit always uses the price that just printed: it is a
                        // buy-back with unlimited risk, so it must not wait at a limit the market has already moved past.
                        decimal reference = decision == Decision.ExitTarget
                            ? s.TargetLevel
                            : engine.TrailingActive || shortSell ? ltp : s.StopLevel;
                        if (await orders.PlaceAsync(shortSell, false, contract, reference))
                        {
                            engine.Finish();
                            Console.WriteLine("Exit order sent. Strategy complete.");
                        }
                        else
                        {
                            engine.ExitFailed();
                            Console.Error.WriteLine(engine.State == StrategyState.Done
                                ? "EXIT ORDER FAILED repeatedly. Square off manually NOW."
                                : "EXIT ORDER FAILED. Will retry on the next tick.");
                        }
                        break;
                }

                if (engine.State == StrategyState.Done)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user.
        }
    }

    private static void OnStatus(string status) => Console.WriteLine($"[stream] {status}");

    private static void OnBackupStatus(string status) => Console.WriteLine($"[zerodha] {status}");
}