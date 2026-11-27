namespace SharekhanLogin;

/// <summary>Asks which NSE stocks to follow, resolves them to socket keys, and prints live ticks until stopped.</summary>
internal static class StreamFlow
{
    private const int MaxBodyPreview = 300;

    public static async Task RunAsync(SharekhanOptions options, SharekhanApiClient api, string accessToken)
    {
        string? input = options.StreamSymbols;

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.WriteLine();
            Console.WriteLine("Live prices (WebSocket)");
            Console.WriteLine("Enter NSE stock(s), comma separated: a symbol (RELIANCE,TCS), a scrip code (2885) or a key (NC2885).");
            Console.Write("Stocks (press Enter to skip): ");
            input = Console.ReadLine();
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.WriteLine("Streaming skipped.");
            return;
        }

        List<string> keys = await ResolveKeysAsync(input, api);
        if (keys.Count == 0)
        {
            Console.Error.WriteLine("Nothing to stream: none of the entries could be resolved.");
            return;
        }

        await StreamAsync(options, accessToken, keys);
    }

    private static async Task StreamAsync(SharekhanOptions options, string accessToken, List<string> keys)
    {
        if (options.StreamFeed != "ltp" && options.StreamFeed != "depth")
        {
            Console.WriteLine($"Note: StreamFeed '{options.StreamFeed}' is not one of the values in Sharekhan's samples (ltp, depth); sending it as is.");
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true; // stop streaming cleanly instead of killing the process
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            var stream = new SharekhanStreamClient(options, accessToken);

            Console.WriteLine();
            Console.WriteLine("Streaming... press Enter (or Ctrl+C) to stop.");

            Task streaming = stream.RunAsync(keys, options.StreamFeed, OnMessage, OnStatus, cts.Token);

            DateTime started = DateTime.UtcNow;
            bool hintShown = false;

            ConsoleHelpers.EnterPressed(); // drop any key presses typed earlier

            while (!streaming.IsCompleted)
            {
                if (ConsoleHelpers.EnterPressed())
                {
                    cts.Cancel();
                }

                if (!hintShown && stream.MessagesReceived == 0 && DateTime.UtcNow - started > TimeSpan.FromSeconds(20))
                {
                    hintShown = true;
                    Console.WriteLine(
                        "No data received yet. NSE trades Monday to Friday, 09:15-15:30 IST, so a quiet feed outside those hours is normal. Still waiting...");
                }

                await Task.WhenAny(streaming, Task.Delay(200));
            }

            await streaming; // surfaces a "gave up reconnecting" failure
            Console.WriteLine("Streaming stopped.");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Streaming stopped.");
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

    private static void OnMessage(string message)
    {
        // Replies to our heartbeat are not market data.
        if (message.Trim().Equals("pong", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {TickFormatter.Format(message)}");
    }

    private static void OnStatus(string status) => Console.WriteLine($"[stream] {status}");

    private static async Task<List<string>> ResolveKeysAsync(string input, SharekhanApiClient api)
    {
        var keys = new List<string>();
        List<Scrip>? master = null;
        bool masterTried = false;

        foreach (string entry in input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (InstrumentKey.TryParseDirect(entry, out string direct))
            {
                AddKey(keys, direct, entry);
                continue;
            }

            if (!masterTried)
            {
                masterTried = true;
                master = await LoadMasterAsync(api);
            }

            if (master is null)
            {
                Console.Error.WriteLine($"  Skipping '{entry}': the scrip master isn't available. Use its scrip code instead (e.g. 2885).");
                continue;
            }

            (List<Scrip> matches, bool exact) = ScripMaster.Search(master, entry);
            Scrip? chosen = Choose(entry, matches, exact);
            if (chosen != null)
            {
                AddKey(keys, InstrumentKey.FromCode(chosen.Code), Describe(chosen));
            }
        }

        return keys;
    }

    private static async Task<List<Scrip>?> LoadMasterAsync(SharekhanApiClient api)
    {
        Console.WriteLine("Downloading the NSE scrip master to look up symbols...");

        try
        {
            ApiResult result = await api.GetMasterAsync(InstrumentKey.NseCash);
            if (!result.IsSuccess)
            {
                Console.Error.WriteLine($"Scrip master request failed (HTTP {result.StatusCode}): {Preview(result.Body)}");
                return null;
            }

            List<Scrip> scrips = ScripMaster.Parse(result.Body);
            Console.WriteLine($"{scrips.Count} NSE instruments loaded.");
            return scrips;
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Network error while downloading the scrip master: {ex.Message}");
            return null;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("Downloading the scrip master timed out.");
            return null;
        }
    }

    private static Scrip? Choose(string query, List<Scrip> matches, bool exact)
    {
        if (matches.Count == 0)
        {
            Console.WriteLine($"  '{query}': no NSE instrument found.");
            return null;
        }

        if (exact && matches.Count == 1)
        {
            return matches[0];
        }

        if (exact)
        {
            // Several rows for one symbol usually means several series; the plain equity series is what people mean.
            List<Scrip> equity = matches
                .Where(m => string.Equals(m.Series, "EQ", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (equity.Count == 1)
            {
                return equity[0];
            }
        }

        Console.WriteLine(exact
            ? $"  '{query}' matches several instruments:"
            : $"  '{query}' has no exact match. Closest:");

        for (int i = 0; i < matches.Count; i++)
        {
            Console.WriteLine($"    {i + 1}. {Describe(matches[i])}");
        }

        Console.Write("  Pick a number (Enter to skip): ");
        string? answer = Console.ReadLine();

        return int.TryParse(answer, out int number) && number >= 1 && number <= matches.Count
            ? matches[number - 1]
            : null;
    }

    private static void AddKey(List<string> keys, string key, string label)
    {
        if (keys.Contains(key))
        {
            Console.WriteLine($"  {key}: already added.");
            return;
        }

        keys.Add(key);
        Console.WriteLine($"  + {key}  {label}");
    }

    private static string Describe(Scrip scrip)
    {
        string text = $"{scrip.Symbol} (scrip code {scrip.Code})";

        if (!string.IsNullOrWhiteSpace(scrip.Name) &&
            !scrip.Name.Equals(scrip.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            text += $" - {scrip.Name}";
        }

        if (!string.IsNullOrWhiteSpace(scrip.Series))
        {
            text += $" [{scrip.Series}]";
        }

        return text;
    }

    private static string Preview(string body) =>
        body.Length <= MaxBodyPreview ? body : body[..MaxBodyPreview] + "...";
}
