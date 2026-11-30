using System.Security.Cryptography;
using System.Text.Json;
using SharekhanLogin;

Console.WriteLine("Sharekhan API: login, current positions, mirrored into a second account");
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

    // ---- Pull the account's current positions --------------------------------------------------------
    Console.WriteLine();
    Console.WriteLine($"Step 4 - fetching positions for customer {ConsoleHelpers.Mask(customerId)}...");
    var api = new SharekhanApiClient(options, http, FinalAccessToken);
    ApiResult positions = await api.GetPositionsAsync(customerId);

    Console.WriteLine($"HTTP {positions.StatusCode}");
    int? count = ConsoleHelpers.CountRecords(positions.Body);
    if (count.HasValue)
    {
        Console.WriteLine($"{count.Value} record(s) returned.");
    }
    Console.WriteLine(ConsoleHelpers.PrettyJson(positions.Body));

    int exitCode = 0;
    if (!positions.IsSuccess)
    {
        // The access token is valid, so live prices can still work; remember the failure for the exit code.
        Console.Error.WriteLine("Sharekhan rejected the positions request (see the response above).");
        exitCode = 2;
    }
    else
    {
        // ---- Any open position in this account is repeated in the second account ----------------------
        int mirrorCode = await PositionMirror.RunAsync(positions.Body, follower, customerId, FinalAccessToken ?? string.Empty);
        if (mirrorCode != 0)
        {
            exitCode = mirrorCode;
        }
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
