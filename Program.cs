using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SharekhanLogin;

Console.WriteLine("Sharekhan API: login, watch positions every 2 s, copy new trades into a second account");
Console.WriteLine("=======================================================================================");

// ---- Static settings: API key, Secure Key, customer ID and friends -----------------------------------
SharekhanOptions options;
try
{
    options = SharekhanOptions.Load();
    options.Validate();
}
catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException)
{
    Console.Error.WriteLine($"Configuration error: {ex.Message}");
    return 1;
}

string customerId = options.HasCustomerId ? options.CustomerId ?? "" : "";
if (customerId.Length == 0)
{
    // Asked up front so everything after the browser login runs without further prompts.
    Console.Write("CustomerId is not set. Enter your Sharekhan customer ID: ");
    customerId = Console.ReadLine()?.Trim() ?? "";
    if (customerId.Length == 0)
    {
        Console.Error.WriteLine("A customer ID is required to fetch positions. Set CustomerId in appsettings.json.");
        return 1;
    }
}

// ---- Second account (receives the mirrored trades): ApiKey + AccessToken come from Sumit.json ---------
FollowerAccount follower;
try
{
    follower = FollowerAccount.Load();
}
catch (Exception ex) when (ex is InvalidOperationException or IOException)
{
    Console.Error.WriteLine($"Second account (Sumit.json): {ex.Message}");
    return 1;
}

if (follower.CustomerId.Length == 0)
{
    Console.Write("Sumit.json has no CustomerId. Enter the SECOND account's Sharekhan customer ID: ");
    follower.CustomerId = Console.ReadLine()?.Trim() ?? "";
    if (follower.CustomerId.Length == 0)
    {
        Console.Error.WriteLine("The second account's customer ID is required to mirror trades. Add CustomerId to Sumit.json.");
        return 1;
    }
}

Console.WriteLine($"API key     : {ConsoleHelpers.Mask(options.ApiKey)}");
Console.WriteLine($"Customer ID : {ConsoleHelpers.Mask(customerId)}");
Console.WriteLine($"Version id  : {(options.VersionId?.ToString() ?? "(none)")}");
Console.WriteLine($"Vendor key  : {(options.VendorKey is null ? "(none - customer login)" : "set")}");
Console.WriteLine($"Redirect URL: {options.RedirectUri}");
Console.WriteLine($"Stream      : {options.StreamFeed} for {(options.StreamSymbols ?? "(asked after login)")}");
Console.WriteLine(
    $"Mirror to   : customer {ConsoleHelpers.Mask(follower.CustomerId)}, API key {ConsoleHelpers.Mask(follower.ApiKey)}, " +
    (follower.DryRun ? "DRY RUN (orders are only printed)" : "LIVE (orders will be sent)"));
Console.WriteLine(
    follower.TokenExpiry is { } expiry
        ? $"2nd token    : {(follower.IsTokenExpired ? "EXPIRED" : "valid")} until {expiry.ToLocalTime():yyyy-MM-dd HH:mm}"
        : "2nd token    : expiry unknown");

if (options.VersionId is not null and not 1005 and not 1006)
{
    Console.WriteLine("Warning: Sharekhan's sample lists only 1005 and 1006 as allowed versionId values.");
}

// 60s because the NSE scrip master download is a large response.
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var auth = new SharekhanAuthClient(options, http);
string? FinalAccessToken = string.Empty;
// ---- Request token: command line / config, or captured from the browser redirect ----------------------
// Usage: dotnet run -- "<redirected URL or request token>"   (skips the browser step)

try
{
    string? input = args.Length > 0 ? args[0] : options.RequestToken;
    if (string.IsNullOrWhiteSpace(options.AccessToken))
    {

        if (string.IsNullOrWhiteSpace(input))
        {
            input = await LoginFlow.AcquireRequestTokenAsync(options, auth);
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.Error.WriteLine("No request token provided.");
            return 1;
        }

        // ---- Exchange the request token for an access token ----------------------------------------------
        string requestToken = RequestTokenParser.Extract(input);

        Console.WriteLine();
        Console.WriteLine("Step 3 - exchanging the request token for an access token...");
        ApiResult login = await auth.GenerateAccessTokenAsync(requestToken);

        if (!AccessTokenParser.TryExtract(login.Body, out string accessToken, out string tokenPath))
        {
            Console.Error.WriteLine($"Login did not return an access token (HTTP {login.StatusCode}). Response:");
            Console.Error.WriteLine(ConsoleHelpers.PrettyJson(login.Body));
            Console.Error.WriteLine("Request tokens are single use, so sign in again to get a new one.");
            return 2;
        }
        FinalAccessToken = accessToken;
    }
    else
    {
        FinalAccessToken = options.AccessToken;
    }

    // Console.WriteLine($"Logged in. Access token received ({ConsoleHelpers.Mask(FinalAccessToken)}..., read from '{tokenPath}').");
    if (options.PrintAccessToken)
    {
        Console.WriteLine($"Access token: {FinalAccessToken}");
    }

    // ---- Watch the main account: every poll copies whatever is new into the second account -----------
    var pollInterval = TimeSpan.FromSeconds(2);
    var minimumGap = TimeSpan.FromMilliseconds(250); // never hammer the API if a poll is slow

    Console.WriteLine();
    Console.WriteLine(
        $"Step 4 - watching positions for customer {ConsoleHelpers.Mask(customerId)} " +
        $"every {pollInterval.TotalSeconds:0.#} s. Press Ctrl+C to stop.");

    PositionMirror mirror;
    try
    {
        mirror = new PositionMirror(follower, customerId, FinalAccessToken ?? string.Empty);
    }
    catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException or JsonException)
    {
        Console.Error.WriteLine($"Can't start mirroring: {ex.Message}");
        return 4;
    }

    Console.WriteLine($"Ledger      : {mirror.LedgerSummary}");

    // The shared client above allows 60 s for the big scrip master download; a poll every 2 s needs a short
    // timeout, otherwise one hung request would blind the watcher for a minute.
    using var pollHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    var api = new SharekhanApiClient(options, pollHttp, FinalAccessToken);

    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, args) =>
    {
        args.Cancel = true; // let an order that is in flight finish, then leave the loop
        stop.Cancel();
    };
    Console.CancelKeyPress += onCancel;

    int pollNumber = 0, failedPolls = 0, ordersPlaced = 0, ordersFailed = 0;
    DateTime lastHeartbeat = DateTime.UtcNow;

    void PollFailed(string why)
    {
        failedPolls++;
        if (failedPolls == 1 || failedPolls % 30 == 0)
        {
            Console.Error.WriteLine($"[{PositionMirror.Stamp()}] Position poll failed ({failedPolls} in a row): {why}");
        }
    }

    static string Shorten(string? text) =>
        string.IsNullOrEmpty(text) ? "(empty)" : text.Length <= 200 ? text : text[..200] + "...";

    try
    {
        while (!stop.IsCancellationRequested)
        {
            var tick = Stopwatch.StartNew();

            try
            {
                ApiResult positions = await api.GetPositionsAsync(customerId);

                if (positions.StatusCode == 401)
                {
                    Console.Error.WriteLine(
                        $"[{PositionMirror.Stamp()}] Sharekhan rejected the access token (HTTP 401). " +
                        "Sign in again to get a new one. Stopping.");
                    return 2;
                }

                if (!positions.IsSuccess)
                {
                    PollFailed($"HTTP {positions.StatusCode}: {Shorten(positions.Body)}");
                }
                else
                {
                    if (failedPolls > 0)
                    {
                        Console.WriteLine($"[{PositionMirror.Stamp()}] Position poll works again after {failedPolls} failure(s).");
                        failedPolls = 0;
                    }

                    if (pollNumber++ == 0)
                    {
                        // Full response once, so the field names can be checked; after that only changes are printed.
                        Console.WriteLine($"HTTP {positions.StatusCode}");
                        int? recordCount = ConsoleHelpers.CountRecords(positions.Body);
                        if (recordCount.HasValue)
                        {
                            Console.WriteLine($"{recordCount.Value} record(s) returned.");
                        }
                        Console.WriteLine(ConsoleHelpers.PrettyJson(positions.Body));
                    }

                    // ---- Only what is new since the ledger was last updated is repeated in the second account ----
                    SyncReport report = await mirror.SyncAsync(positions.Body, stop.Token);
                    ordersPlaced += report.Placed;
                    ordersFailed += report.Failed;
                }
            }
            catch (HttpRequestException ex)
            {
                PollFailed(ex.Message);
            }
            catch (TaskCanceledException) when (!stop.IsCancellationRequested)
            {
                PollFailed("the request timed out.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                PollFailed($"{ex.GetType().Name}: {ex.Message}");
            }

            if (failedPolls == 0 && DateTime.UtcNow - lastHeartbeat >= TimeSpan.FromSeconds(60))
            {
                lastHeartbeat = DateTime.UtcNow;
                Console.WriteLine(
                    $"[{PositionMirror.Stamp()}] watching: {mirror.OpenCount} open in the main account, " +
                    $"{mirror.TrackedCount} in the ledger, {ordersPlaced} order(s) " +
                    $"{(follower.DryRun ? "simulated" : "placed")}, {ordersFailed} failed so far.");
            }

            TimeSpan wait = pollInterval - tick.Elapsed;
            await Task.Delay(wait < minimumGap ? minimumGap : wait, stop.Token);
        }
    }
    catch (OperationCanceledException)
    {
        // Ctrl+C: fall through to the summary.
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
        mirror.Dispose();
    }

    Console.WriteLine();
    Console.WriteLine(
        $"Stopped. {ordersPlaced} order(s) {(follower.DryRun ? "simulated" : "placed")}, {ordersFailed} failed.");
    return ordersFailed > 0 ? 4 : 0;
}
catch (Exception ex) when (ex is FormatException or CryptographicException or InvalidOperationException)
{
    Console.Error.WriteLine($"Login failed: {ex.Message}");
    return 2;
}
catch (HttpRequestException ex)
{
    Console.Error.WriteLine($"Network error: {ex.Message}");
    return 3;
}
catch (TaskCanceledException)
{
    Console.Error.WriteLine("The request to Sharekhan timed out.");
    return 3;
}