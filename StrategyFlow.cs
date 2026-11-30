using System.Collections.Concurrent;
using System.Runtime;
using System.Threading.Channels;

namespace SharekhanLogin;

/// <summary>
/// NIFTY options strategy over the WebSocket:
///   1. Load the NSE F&amp;O scrip master and take the nearest upcoming NIFTY expiry.
///   2. Subscribe to that expiry's CE/PE contracts for a few seconds and pick the CE and the PE whose premium is in
///      the PickMin-PickMax band.
///   3. Watch those two. Buy the first to cross up through EntryPrice.
///   4. Once the buy is placed, drop the other option: the stream is re-opened with only the bought contract, and
///      only that position is followed until TargetPrice or StopPrice.
/// </summary>
internal static class StrategyFlow
{
    private const string Feed = "ltp";
    private const int LargeSubscription = 400;

    public static async Task RunAsync(
        SharekhanOptions options, SharekhanApiClient api, string accessToken, string customerId,
        ZerodhaMirror? mirror = null)
    {
        StrategySettings s = options.Strategy;

        string? problem = s.Validate();
        if (problem is not null)
        {
            Console.Error.WriteLine($"Strategy settings problem: {problem}");
            return;
        }

        Console.WriteLine();
        Console.WriteLine($"{s.Underlying} options strategy ({(s.DryRun ? "DRY RUN - no orders will be sent" : "LIVE - real orders")})");
        Console.WriteLine($"  Pick   : nearest-expiry CE and PE with premium {s.PickMin}-{s.PickMax}");
        Console.WriteLine($"  Enter  : buy the first one that rises to {s.EntryPrice}");
        Console.WriteLine($"  Exit   : sell at {s.TargetPrice}, or at {s.StopPrice} if it falls that far first");
        Console.WriteLine($"  Size   : {s.Lots} lot(s) x {s.LotSize} = {s.Lots * s.LotSize} qty");
        if (mirror is not null)
        {
            Console.WriteLine($"  Mirror : {mirror.Describe()}");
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
            List<OptionContract> chosen = await ScanAsync(options, accessToken, contracts, picked, userCts.Token);
            if (chosen.Count == 0 || userCts.IsCancellationRequested)
            {
                return;
            }

            // Let the server release the scan connection before opening the next one (some servers allow only one
            // connection per access token and close the newer one while the older is still closing).
            Console.WriteLine("Opening a fresh connection for the picked contracts in 3s...");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), userCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await WatchAsync(options, api, accessToken, customerId, chosen, picked, userCts, mirror);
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
        Console.WriteLine("Downloading the NSE F&O scrip master...");

        List<OptionContract> all;
        try
        {
            ApiResult result = await api.GetMasterAsync(InstrumentKey.NseFno);
            if (!result.IsSuccess)
            {
                string preview = result.Body.Length <= 300 ? result.Body : result.Body[..300] + "...";
                Console.Error.WriteLine($"F&O scrip master request failed (HTTP {result.StatusCode}): {preview}");
                return null;
            }

            all = OptionMaster.Parse(result.Body, s.Underlying);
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

        DateTime today = DateTime.UtcNow.AddHours(5.5).Date; // IST calendar day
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

    /// <summary>Listens to every contract for ScanSeconds and returns the CE and PE nearest the middle of the band.</summary>
    private static async Task<List<OptionContract>> ScanAsync(
        SharekhanOptions options,
        string accessToken,
        List<OptionContract> contracts,
        Dictionary<string, decimal> picked,
        CancellationToken userToken)
    {
        StrategySettings s = options.Strategy;
        Dictionary<string, OptionContract> byCode = contracts.ToDictionary(c => c.Code);
        var latest = new ConcurrentDictionary<string, decimal>();
        int unmatched = 0;
        int received = 0;
        string? firstRaw = null;

        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        scanCts.CancelAfter(TimeSpan.FromSeconds(s.ScanSeconds));

        Console.WriteLine($"Scanning prices for {s.ScanSeconds}s to find premiums in {s.PickMin}-{s.PickMax}...");

        var stream = new SharekhanStreamClient(options, accessToken);
        await stream.RunAsync(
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
            scanCts.Token);

        if (userToken.IsCancellationRequested)
        {
            Console.WriteLine("Stopped.");
            return new List<OptionContract>();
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

            return new List<OptionContract>();
        }

        if (unmatched > 0)
        {
            Console.WriteLine($"({unmatched} ticks could not be matched to a contract and were ignored.)");
        }

        decimal middle = (s.PickMin + s.PickMax) / 2m;

        OptionContract? Pick(string type) => contracts
            .Where(c => c.Type == type && latest.TryGetValue(c.Code, out decimal p) && p >= s.PickMin && p <= s.PickMax)
            .OrderBy(c => Math.Abs(latest[c.Code] - middle))
            .FirstOrDefault();

        var chosen = new List<OptionContract>();
        foreach (string type in new[] { "CE", "PE" })
        {
            OptionContract? pick = Pick(type);
            if (pick is null)
            {
                Console.WriteLine($"No {type} with a premium in {s.PickMin}-{s.PickMax} was seen.");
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

        return chosen;
    }

    private static async Task WatchAsync(
        SharekhanOptions options,
        SharekhanApiClient api,
        string accessToken,
        string customerId,
        List<OptionContract> chosen,
        Dictionary<string, decimal> startPrices,
        CancellationTokenSource userCts,
        ZerodhaMirror? mirror)
    {
        StrategySettings s = options.Strategy;
        Dictionary<string, OptionContract> byCode = chosen.ToDictionary(c => c.Code);
        var engine = new StrategyEngine(s, startPrices);
        var orders = new OrderPlacer(api, s, customerId, mirror);
        var channel = Channel.CreateUnbounded<(string Code, decimal Ltp)>();
        long lastTickTicks = DateTime.UtcNow.Ticks;
        DateTime lastWarning = DateTime.MinValue;

        // Set the moment a buy is placed: from then on every other option is ignored, and the stream is re-opened
        // with only that contract.
        string?[] onlyCode = new string?[1];
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token);

        void OnMessage(string message)
        {
            foreach (Tick tick in TickParser.Parse(message))
            {
                string? code = tick.ResolvedCode;
                string? only = Volatile.Read(ref onlyCode[0]);

                if (code is null || !byCode.ContainsKey(code) || (only is not null && code != only))
                {
                    continue;
                }

                Interlocked.Exchange(ref lastTickTicks, DateTime.UtcNow.Ticks);
                channel.Writer.TryWrite((code, tick.Ltp));
            }
        }

        void OnEntered(string code)
        {
            Volatile.Write(ref onlyCode[0], code);
            entered.TrySetResult(code);
        }

        Task StartStream(IReadOnlyList<string> keys, CancellationToken token) =>
            new SharekhanStreamClient(options, accessToken).RunAsync(keys, Feed, OnMessage, OnStatus, token);

        CancellationTokenSource streamCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);

        Console.WriteLine();
        Console.WriteLine("Watching... press Enter (or Ctrl+C) to stop.");

        Task streaming = StartStream(chosen.Select(c => c.Key).ToList(), streamCts.Token);
        Task consumer = ConsumeAsync(channel.Reader, engine, byCode, orders, s, OnEntered, runCts.Token);
        bool switched = false;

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

                    streamCts.Cancel();
                    await streaming; // returns normally once cancelled
                    streamCts.Dispose();

                    // Give the server a moment to release the old connection before opening the new one.
                    await Task.Delay(TimeSpan.FromSeconds(2), runCts.Token);

                    streamCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                    streaming = StartStream(new List<string> { position.Key }, streamCts.Token);
                    continue;
                }

                if (streaming.IsCompleted)
                {
                    break; // stopped by the user, or reconnecting failed (surfaced below)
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
        ChannelReader<(string Code, decimal Ltp)> reader,
        StrategyEngine engine,
        Dictionary<string, OptionContract> byCode,
        OrderPlacer orders,
        StrategySettings s,
        Action<string> onEntered,
        CancellationToken cancellationToken)
    {
        var lastShown = new Dictionary<string, decimal>();

        try
        {
            await foreach (var (code, ltp) in reader.ReadAllAsync(cancellationToken))
            {
                // Once a position is open, ignore anything queued for the other option.
                if (engine.EntryCode is not null && code != engine.EntryCode)
                {
                    continue;
                }

                OptionContract contract = byCode[code];

                // Every tick is still checked by the engine below; only the printing skips a backlog (for example
                // while an order request was in flight), so the screen shows the latest price, not old ones.
                bool caughtUp = !reader.CanCount || reader.Count == 0;
                if (caughtUp && (!lastShown.TryGetValue(code, out decimal shown) || shown != ltp))
                {
                    lastShown[code] = ltp;
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {contract.TradingSymbol,-26}  {contract.Strike}  {contract.Type}  LTP {ltp}");
                }

                Decision decision = engine.OnTick(code, ltp);

                switch (decision)
                {
                    case Decision.Buy:
                        Console.WriteLine($">>> ENTRY: {contract.TradingSymbol}  {contract.Strike}  {contract.Type} rose to {ltp} (trigger {s.EntryPrice}). Buying.");

                        if (await orders.PlaceAsync(true, contract, s.EntryPrice))
                        {
                            engine.EntryPlaced(code);
                            onEntered(code);
                            Console.WriteLine("Entry order sent. Watching for the exit...");
                        }
                        else
                        {
                            engine.Abort();
                            Console.Error.WriteLine("Entry order failed; strategy stopped. Check your order book to be sure nothing was placed.");
                        }
                        break;

                    case Decision.SellTarget:
                    case Decision.SellStop:
                        string why = decision == Decision.SellTarget
                            ? $"target {s.TargetPrice} reached"
                            : $"stop {s.StopPrice} hit";
                        Console.WriteLine($">>> EXIT: {contract.TradingSymbol}  {contract.Strike}  {contract.Type} at {ltp}, {why}. Selling.");
                        if (await orders.PlaceAsync(false, contract, ltp >= s.TargetPrice ? s.TargetPrice : s.StopPrice))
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
}