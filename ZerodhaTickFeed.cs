using System.Diagnostics;
using KiteConnect;

namespace SharekhanLogin;

/// <summary>
/// Live prices (LTP) for option contracts over Zerodha's Kite WebSocket. The strategy uses it as a backup when the
/// Sharekhan stream fails.
///
/// The contracts are Sharekhan's. Each one is matched to its Zerodha instrument token by the caller (ZerodhaMirror
/// already holds the NFO instruments list), and every price is reported under the SAME scrip code Sharekhan uses,
/// so the strategy cannot tell which broker a price came from.
///
/// Nothing is connected until <see cref="RunAsync"/> is called. Kite's streaming belongs to the paid Kite Connect
/// plan: an app on the free Personal plan has no market data, and then the connection fails with a clear message.
/// </summary>
internal sealed class ZerodhaTickFeed
{
    // Kite sends a heartbeat every second even when nothing trades. If nothing at all arrives for this long, the
    // Kite library reconnects by itself and re-subscribes.
    private const int ReconnectIntervalSeconds = 5;
    private const int ReconnectTries = 5;

    // The Kite library does not always notice that the server ended the session (after a normal close from the
    // server it neither reconnects nor reports a close). So the stream is also watched from here: if it stays
    // disconnected for this long, the feed gives up and the caller is told, instead of waiting in silence.
    private static readonly TimeSpan MaxOffline = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private readonly string _apiKey;
    private readonly string _accessToken;
    private readonly Func<OptionContract, uint?> _resolveToken;
    private readonly string? _socketRoot;

    /// <param name="resolveToken">Finds the Zerodha instrument token of a Sharekhan contract, or null if there is none.</param>
    /// <param name="socketRoot">Overrides Kite's WebSocket address (wss://ws.kite.trade/); for tests only.</param>
    public ZerodhaTickFeed(
        string apiKey, string accessToken, Func<OptionContract, uint?> resolveToken, string? socketRoot = null)
    {
        _apiKey = apiKey;
        _accessToken = accessToken;
        _resolveToken = resolveToken;
        _socketRoot = socketRoot;
    }

    /// <summary>
    /// Streams prices for <paramref name="contracts"/> until <paramref name="cancellationToken"/> is cancelled
    /// (returns normally) or the stream cannot deliver any more (throws InvalidOperationException).
    /// <paramref name="onPrice"/> receives the Sharekhan scrip code and the last traded price, and must not throw.
    /// <paramref name="onSubscribed"/> (optional) is called once the subscription has been sent, which is when prices
    /// start to flow.
    /// </summary>
    public async Task RunAsync(
        IReadOnlyList<OptionContract> contracts,
        Action<string, decimal> onPrice,
        Action<string> onStatus,
        CancellationToken cancellationToken,
        Action? onSubscribed = null)
    {
        var codeByToken = new Dictionary<uint, string>();
        var unmatched = new List<string>();
        foreach (OptionContract contract in contracts)
        {
            uint? token = _resolveToken(contract);
            if (token is null)
            {
                unmatched.Add(contract.TradingSymbol);
                continue;
            }

            codeByToken[token.Value] = contract.Code;
        }

        if (unmatched.Count > 0)
        {
            onStatus(unmatched.Count <= 3
                ? $"No Zerodha instrument matches {string.Join(", ", unmatched)}, so they get no prices from Zerodha."
                : $"No Zerodha instrument matches {unmatched.Count} of {contracts.Count} contracts (for example " +
                  $"{string.Join(", ", unmatched.Take(3))}), so they get no prices from Zerodha.");
        }

        if (codeByToken.Count == 0)
        {
            throw new InvalidOperationException(
                "Zerodha cannot supply prices: none of the followed contracts matches a Zerodha instrument.");
        }

        try
        {
            await StreamAsync(codeByToken, onPrice, onStatus, onSubscribed, cancellationToken);
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not OperationCanceledException)
        {
            // Callers only expect InvalidOperationException from a feed that gave up.
            throw new InvalidOperationException($"The Zerodha stream failed: {ex.Message}", ex);
        }
    }

    private async Task StreamAsync(
        Dictionary<uint, string> codeByToken,
        Action<string, decimal> onPrice,
        Action<string> onStatus,
        Action? onSubscribed,
        CancellationToken cancellationToken)
    {
        int stopping = 0; // 1 once we are shutting down, so late callbacks from the Kite library stay quiet
        string? lastError = null;
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        bool Running() => Volatile.Read(ref stopping) == 0;

        var ticker = new Ticker(
            _apiKey, _accessToken, Root: _socketRoot,
            Reconnect: true, ReconnectInterval: ReconnectIntervalSeconds, ReconnectTries: ReconnectTries);

        // These run on thread-pool threads owned by the Kite library. An exception thrown out of OnTick would end
        // its receive loop for good, so nothing may escape from it.
        ticker.OnTick += tick =>
        {
            try
            {
                if (Running() && codeByToken.TryGetValue(tick.InstrumentToken, out string? code))
                {
                    onPrice(code, tick.LastPrice);
                }
            }
            catch (Exception ex)
            {
                onStatus($"Could not handle a price update: {ex.Message}");
            }
        };

        ticker.OnConnect += () =>
        {
            if (Running())
            {
                onStatus("Connected to the Zerodha stream.");
            }
        };

        ticker.OnError += message =>
        {
            lastError = message;
            if (Running())
            {
                onStatus(message);
            }
        };

        ticker.OnReconnect += () =>
        {
            if (Running())
            {
                onStatus("No data from Zerodha, reconnecting...");
            }
        };

        ticker.OnNoReconnect += () => failed.TrySetResult(
            new InvalidOperationException($"The Zerodha stream gave up after {ReconnectTries} failed reconnect attempts."));

        ticker.OnClose += () =>
        {
            // The library only reports a close like this when the server ended the session (or refused it).
            if (Running())
            {
                failed.TrySetResult(new InvalidOperationException("The Zerodha stream was closed by the server."));
            }
        };

        try
        {
            // Connect() blocks until the handshake is done, and reports a failure through OnError instead of throwing.
            await Task.Run(ticker.Connect);

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!ticker.IsConnected)
            {
                throw new InvalidOperationException(
                    "Could not connect to the Zerodha stream" + (lastError is null ? "." : $" ({lastError}).") +
                    " Check that the Zerodha access token is valid and that your Kite Connect app is on the paid " +
                    "plan, which is the one that includes live market data.");
            }

            uint[] tokens = codeByToken.Keys.ToArray();
            ticker.Subscribe(tokens);
            ticker.SetMode(tokens, Constants.MODE_LTP);
            onStatus($"Subscribed to {tokens.Length} instrument(s), feed 'ltp'.");
            onSubscribed?.Invoke();

            Task stopped = Task.Delay(Timeout.Infinite, cancellationToken);
            long? offlineSince = null;

            while (true)
            {
                Task finished = await Task.WhenAny(failed.Task, stopped, Task.Delay(PollInterval));

                if (ReferenceEquals(finished, failed.Task))
                {
                    throw await failed.Task;
                }

                if (ReferenceEquals(finished, stopped))
                {
                    return;
                }

                if (ticker.IsConnected)
                {
                    offlineSince = null; // the library reconnected by itself
                    continue;
                }

                offlineSince ??= Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(offlineSince.Value) >= MaxOffline)
                {
                    throw new InvalidOperationException(
                        $"The Zerodha stream has been disconnected for {MaxOffline.TotalSeconds:0}s" +
                        (lastError is null ? "." : $" (last message: {lastError})."));
                }
            }
        }
        finally
        {
            Volatile.Write(ref stopping, 1);
            ticker.DisableReconnect();
            await CloseAsync(ticker);
        }
    }

    /// <summary>Ticker.Close() waits for the server's answer to the close handshake; a silent server must not hold us up.</summary>
    private static async Task CloseAsync(Ticker ticker)
    {
        Task close = Task.Run(() =>
        {
            try
            {
                ticker.Close();
            }
            catch (Exception)
            {
                // Best effort only; the connection is being thrown away.
            }
        });

        await Task.WhenAny(close, Task.Delay(CloseTimeout));
    }
}