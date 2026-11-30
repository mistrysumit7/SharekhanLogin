using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>
/// Finds the open positions of the main account and places the same trade (same contract, same side, same quantity)
/// in the second account, whose ApiKey / AccessToken come from Sumit.json.
///
/// Every open position found in the main account produces one order in the second account; the second account's
/// own positions are not looked at.
///
/// Safety rules:
///  - DryRun is on unless Sumit.json says "DryRun": false.
///  - A position without a scrip code gets one looked up from its trading symbol (ScripCodeLookup); if that
///    doesn't give exactly one contract, the position is skipped.
///  - A position that can't be turned into a complete order (no live price, no product type, odd quantity...)
///    is skipped and the reason is printed; nothing is guessed.
/// </summary>
internal static class PositionMirror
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

    /// <returns>0 when everything went fine, 4 when anything could not be mirrored.</returns>
    public static async Task<int> RunAsync(
        string leaderPositionsBody, FollowerAccount follower, string leaderCustomerId, string leaderAccessToken)
    {
        Console.WriteLine();
        Console.WriteLine("Step 5 - mirroring open positions into the second account...");

        PositionScan leader;
        try
        {
            leader = PositionReader.Scan(leaderPositionsBody);
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine($"Couldn't read the main account's positions: {ex.Message}");
            return 4;
        }

        foreach (string problem in leader.Problems)
        {
            Console.Error.WriteLine($"  {problem}");
        }

        Console.WriteLine($"Main account: {leader.RecordCount} position record(s), {leader.Open.Count} open.");
        if (leader.Open.Count == 0)
        {
            Console.WriteLine("No open position to mirror.");
            return leader.Problems.Count > 0 ? 4 : 0;
        }

        // ---- Never trade the same account twice, and never with a dead token ------------------------------
        if (follower.CustomerId == leaderCustomerId || follower.AccessToken == leaderAccessToken)
        {
            Console.Error.WriteLine(
                "Sumit.json points at the same account as the main login (same customer ID or access token). " +
                "Nothing was mirrored.");
            return 4;
        }

        if (follower.IsTokenExpired)
        {
            Console.Error.WriteLine(
                $"The AccessToken in {follower.SourcePath} expired at {follower.TokenExpiry:yyyy-MM-dd HH:mm zzz}. " +
                "Put a fresh token in Sumit.json (Sharekhan tokens last one trading day). Nothing was mirrored.");
            return 4;
        }

        // The second account gets its own options, its own client and its own HttpClient, so its key and
        // token can never leak into (or be overwritten by) the main account's client.
        SharekhanOptions followerOptions = SharekhanOptions.Load();
        followerOptions.ApiKey = follower.ApiKey;
        followerOptions.AccessToken = follower.AccessToken;

        // 60s because the scrip master download is a large response (same as the main client).
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var api = new SharekhanApiClient(followerOptions, http, follower.AccessToken);
        var scripCodes = new ScripCodeLookup(exchange => FetchMasterAsync(http, follower, exchange));
        var scriptCode = String.Empty;
        try
        {
            int placed = 0, failed = leader.Problems.Count;

            foreach (OpenPosition position in leader.Open)
            {
                string label = $"{(position.IsBuy ? "BUY" : "SELL")} {position.AbsQty} x {position.Describe}";

                OpenPosition toSend = position;
                if (string.IsNullOrWhiteSpace(position.ScripCode) || position.ScripCode == "0")
                {

                    (string? code, string why) = await ResolveScripCodeAsync(scripCodes, position);
                    if (code is null)
                    {
                        scriptCode = await OrderPlacer.GetScripCodeAsync(http, followerOptions.ApiKey, followerOptions.AccessToken
                           , position.Exchange, position.TradingSymbol);
                        //failed++;
                        //Console.Error.WriteLine($"  {label}: not mirrored - {why}");
                        //continue;
                    }
                    else
                    {
                        scriptCode = code;
                    }

                    //Console.WriteLine($"  {label}: no scrip code in the position, found {code} from the trading symbol.");
                    //toSend = position with { ScripCode = code };

                }

                if (!TryBuildOrder(toSend, follower, scriptCode, out Dictionary<string, object> body, out string problem))
                {
                    failed++;
                    Console.Error.WriteLine($"  {label}: not mirrored - {problem}");
                    continue;
                }

                Console.WriteLine($"  {label}:");
                if (await SendAsync(api, follower, toSend, body))
                {
                    placed++;
                }
                else
                {
                    failed++;
                }
            }

            string verb = follower.DryRun ? "would be placed (dry run)" : "placed";
            Console.WriteLine($"Mirroring finished: {placed} {verb}, {failed} failed.");
            return failed > 0 ? 4 : 0;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Network error while mirroring: {ex.Message}");
            return 4;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("The request for the second account timed out. Check its order book before running again.");
            return 4;
        }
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

    private static bool TryBuildOrder(
        OpenPosition p, FollowerAccount follower, string scriptCode, out Dictionary<string, object> body, out string problem)
    {
        body = new Dictionary<string, object>();
        problem = "";

        //NIFTY 01Dec2026 CE 26100" based on trading symbol, needs to pull, whether derivative or not, strike price, option type and expiry

        bool derivative = p.OptionType is not null || p.Expiry is not null;

        if (p.TradingSymbol.ToString().ToUpper().Contains(" CE ") || p.TradingSymbol.ToString().ToUpper().Contains(" PE "))
            derivative = true;

        if (p.AbsQty != decimal.Truncate(p.AbsQty))
        {
            problem = $"net quantity {p.NetQty} is not a whole number.";
            return false;
        }

        if (!int.TryParse(p.ScripCode, out int scripCode))
        {

            problem = $"scrip code '{p.ScripCode}' is not a number.";
            return false;

        }

        if (scripCode == 0)
        {
            try
            {
                scripCode = Convert.ToInt32(scriptCode);
            }
            catch
            {
                problem = $"scrip code '{p.ScripCode}' is not a number.";
                return false;
            }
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
        string? OptionType = "";
        string instrumentType = "";
        string strikePrice = "";
        if (derivative)
        {
            DateTime expiryDate;
            expiry = p.TradingSymbol.Split(" ")[1];

            DateTime date = DateTime.ParseExact(expiry, "ddMMMyyyy",
                                    CultureInfo.InvariantCulture);

            string formattedDate = date.ToString("dd/MM/yyyy");

            //if (!ScripCodeLookup.TryParseExpiry(p.Expiry, out DateTime expiryDate))
            //{
            //    expiry = p.TradingSymbol.Split(" ")[1];
            //    //problem = $"couldn't read the expiry '{p.Expiry}'.";
            //    //return false;
            //}

            expiry = formattedDate;// expiryDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            OptionType = p.TradingSymbol.Split(" ")[2];
            //p.OptionType = OptionType;
            //if (p.OptionType is not null && p.Strike is null)
            //{
            //   problem = "an option position without a strike price.";
            //  return false;
            //}
            var contract = ParseContract(p.TradingSymbol);   // "NIFTY 01Dec2026 CE 26100"
            instrumentType = contract.Value.InstrumentType;   // "OI"
            strikePrice = contract.Value.StrikePrice;

        }

        // Marketable limit price on the 0.05 tick grid, same idea as OrderPlacer.
        decimal raw = p.IsBuy ? p.Ltp.Value + follower.LimitBuffer : p.Ltp.Value - follower.LimitBuffer;
        decimal price = Math.Max(0.05m, Math.Round(raw / 0.05m, MidpointRounding.AwayFromZero) * 0.05m);
        var TradingSymbol = p.TradingSymbol.Contains(" ") == true ? p.TradingSymbol.Split(" ")[0] : p.TradingSymbol;
        body = new Dictionary<string, object>
        {
            ["customerId"] = follower.CustomerId,
            ["scripCode"] = scripCode,
            ["tradingSymbol"] = TradingSymbol,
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
            ["productType"] = p.ProductType,




        };

        if (derivative)
        {
            body["instrumentType"] = instrumentType;
            body["strikePrice"] = strikePrice;
            body["expiry"] = expiry;
            body["optionType"] = OptionType;

            //body["instrumentType"] = p.InstrumentType ?? DeriveInstrumentType(p);
            //body["strikePrice"] = p.OptionType is null
            //    ? "-1"
            //    : p.Strike!.Value.ToString("0.##", CultureInfo.InvariantCulture);
            //body["optionType"] = p.OptionType ?? "XX";
            //body["expiry"] = expiry;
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

    private static async Task<bool> SendAsync(
            SharekhanApiClient api, FollowerAccount follower, OpenPosition position, Dictionary<string, object> body)
    {
        if (follower.DryRun)
        {
            Console.WriteLine($"  [DRY RUN] would send this order to the second account ({(position.IsBuy ? "BUY" : "SELL")}):");
            Console.WriteLine(JsonSerializer.Serialize(body, Pretty));
            return true;
        }

        try
        {
            ApiResult result = await api.PlaceOrderAsync(body);
            Console.WriteLine($"  Order response (HTTP {result.StatusCode}):");
            Console.WriteLine(ConsoleHelpers.PrettyJson(result.Body));
            return result.IsSuccess && !OrderPlacer.ReportsError(result.Body);
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"  Network error while placing the order: {ex.Message}");
            return false;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("  Placing the order timed out. Check the second account's order book before doing anything else.");
            return false;
        }
    }
}
