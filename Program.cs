using System.Security.Cryptography;
using System.Text.Json;
using SharekhanLogin;

Console.WriteLine("Sharekhan API: login, current positions and live NSE prices");
Console.WriteLine("===========================================================");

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

Console.WriteLine($"API key     : {ConsoleHelpers.Mask(options.ApiKey)}");
Console.WriteLine($"Customer ID : {ConsoleHelpers.Mask(customerId)}");
Console.WriteLine($"Version id  : {(options.VersionId?.ToString() ?? "(none)")}");
Console.WriteLine($"Vendor key  : {(options.VendorKey is null ? "(none - customer login)" : "set")}");
Console.WriteLine($"Redirect URL: {options.RedirectUri}");
Console.WriteLine($"Stream      : {options.StreamFeed} for {(options.StreamSymbols ?? "(asked after login)")}");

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

    //// ---- Pull the account's current positions --------------------------------------------------------
    //Console.WriteLine();
    //Console.WriteLine($"Step 4 - fetching positions for customer {ConsoleHelpers.Mask(customerId)}...");
    var api = new SharekhanApiClient(options, http, FinalAccessToken);
    //ApiResult positions = await api.GetPositionsAsync(customerId);

    //Console.WriteLine($"HTTP {positions.StatusCode}");
    //int? count = ConsoleHelpers.CountRecords(positions.Body);
    //if (count.HasValue)
    //{
    //    Console.WriteLine($"{count.Value} record(s) returned.");
    //}
    //Console.WriteLine(ConsoleHelpers.PrettyJson(positions.Body));

    int exitCode = 0;
    //if (!positions.IsSuccess)
    //{
    //    // The access token is valid, so live prices can still work; remember the failure for the exit code.
    //    Console.Error.WriteLine("Sharekhan rejected the positions request (see the response above).");
    //    exitCode = 2;
    //}

    // ---- Live prices for any NSE stock over the WebSocket --------------------------------------------
    // ---- Optional: mirror every Sharekhan buy/sell into a Zerodha account ---------------------------------
    ZerodhaMirror? mirror = null;
    if (options.Strategy.Enabled && options.Zerodha.Enabled)
    {
        mirror = await ZerodhaMirror.CreateAsync(options);
        if (mirror is null)
        {
            Console.Error.WriteLine("Zerodha mirroring is turned on but could not be set up, so nothing was started. " +
                                    "Fix the problem above, or set Zerodha:Enabled to false to trade on Sharekhan only.");
            return 1;
        }
    }

    // ---- Optional: mirror every Sharekhan buy/sell into a Shoonya account (option lookup + orders only) ----
    var otherMirrors = new List<IOrderMirror>();
    if (options.Strategy.Enabled)
    {
        SharekhanLogin.Mirroring.ShoonyaConfig shoonya = SharekhanLogin.Mirroring.ShoonyaConfig.Load();
        if (shoonya.Enabled)
        {
            ShoonyaOrderMirror? shoonyaMirror = await ShoonyaOrderMirror.CreateAsync(options, shoonya);
            if (shoonyaMirror is null)
            {
                Console.Error.WriteLine("Shoonya mirroring is turned on but could not be set up, so nothing was started. " +
                                        "Fix the problem above, or set Shoonya:Enabled to false to trade without Shoonya.");
                return 1;
            }

            otherMirrors.Add(shoonyaMirror);
        }
    }

    // ---- Optional: mirror every Sharekhan buy/sell into a Motilal Oswal account (contract lookup + orders only) ----
    if (options.Strategy.Enabled)
    {
        MotilalConfig motilal = MotilalConfig.Load();
        if (motilal.Enabled)
        {
            MotilalOrderMirror? motilalMirror = await MotilalOrderMirror.CreateAsync(options, motilal);
            if (motilalMirror is null)
            {
                Console.Error.WriteLine("Motilal Oswal mirroring is turned on but could not be set up, so nothing was started. " +
                                        "Fix the problem above, or set Motilal:Enabled to false to trade without Motilal.");
                return 1;
            }

            otherMirrors.Add(motilalMirror);
        }
    }

    if (options.Strategy.Enabled)
    {
        await StrategyFlow.RunAsync(options, api, FinalAccessToken, customerId, mirror, otherMirrors: otherMirrors);
    }
    else
    {
        await StreamFlow.RunAsync(options, api, FinalAccessToken);
    }

    return exitCode;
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