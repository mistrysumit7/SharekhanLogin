namespace SharekhanLogin;

/// <summary>
/// Settings for mirroring every Sharekhan buy/sell into a Zerodha (Kite Connect) account
/// ("Zerodha" object inside the "Sharekhan" section). Keep ApiKey / ApiSecret / AccessToken in the
/// ZERODHA_API_KEY / ZERODHA_API_SECRET / ZERODHA_ACCESS_TOKEN environment variables rather than in the file.
/// </summary>
public sealed class ZerodhaSettings
{
    /// <summary>When false (the default) nothing is sent to Zerodha.</summary>
    public bool Enabled { get; set; } = true;

    public string ApiKey { get; set; } = "1pykle33mjzd9cn8";

    /// <summary>Needed for the browser login (to turn the request token into an access token).</summary>
    public string ApiSecret { get; set; } = "mpygh5quc7huj38aeog5itdq9xz99d5r";

    /// <summary>
    /// Optional. Kite access tokens expire every day; if this is empty or expired the app opens the Kite login
    /// page and captures the request token itself.
    /// </summary>
    public string? AccessToken { get; set; } = "pmrCrC2Ar7TunjlwqpeKTUCHqhTUWCQg";

    /// <summary>Must match the redirect URL registered for your Kite Connect app. Must be http://localhost or 127.0.0.1.</summary>
    public string RedirectUri { get; set; } = "http://localhost:5000/callback/";

    /// <summary>NRML (carry forward) or MIS (intraday, auto square-off by the broker).</summary>
    public string Product { get; set; } = "NRML";

    /// <summary>LIMIT (priced like the Sharekhan order) or MARKET.</summary>
    public string OrderType { get; set; } = "LIMIT";

    /// <summary>Lots to trade on Zerodha. Null means the same number of lots as the Sharekhan strategy.</summary>
    public int? Lots { get; set; }

    /// <summary>Print the Zerodha order instead of sending it. The strategy's own DryRun also forces this on.</summary>
    public bool DryRun { get; set; } = false;

    /// <summary>Returns a readable problem description, or null if the settings are usable.</summary>
    public string? Validate()
    {
        if (!Enabled)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            return "Zerodha is enabled but ApiKey is not set (Zerodha:ApiKey or ZERODHA_API_KEY).";
        }

        if (string.IsNullOrWhiteSpace(ApiSecret) && string.IsNullOrWhiteSpace(AccessToken))
        {
            return "Zerodha is enabled but neither ApiSecret nor AccessToken is set (ZERODHA_API_SECRET / ZERODHA_ACCESS_TOKEN).";
        }

        if (Product != "NRML" && Product != "MIS")
        {
            return $"Zerodha Product must be NRML or MIS (got '{Product}').";
        }

        if (OrderType != "LIMIT" && OrderType != "MARKET")
        {
            return $"Zerodha OrderType must be LIMIT or MARKET (got '{OrderType}').";
        }

        if (Lots is <= 0)
        {
            return "Zerodha Lots must be positive (or leave it unset to use the strategy's Lots).";
        }

        return null;
    }
}