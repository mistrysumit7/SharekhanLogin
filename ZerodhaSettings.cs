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

    public string ApiKey { get; set; } = "x3077dfd9x40rdx4";

    /// <summary>Needed for the browser login (to turn the request token into an access token).</summary>
    public string ApiSecret { get; set; } = "03dz3e6e316e6q9563i5tmdjyryayigs";

    /// <summary>
    /// Optional. Kite access tokens expire every day; if this is empty or expired the app opens the Kite login
    /// page and captures the request token itself.
    /// </summary>
    public string? AccessToken { get; set; } = "12QNVZjlVNSPcIp5p3qnKfoSd06huyEo";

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

    /// <summary>
    /// Send the Zerodha REST calls (login, instruments, orders, positions) over IPv4 only. Zerodha rejects orders from
    /// any IP address that is not whitelisted in the Kite developer console, and a computer with IPv6 usually reaches
    /// Zerodha from an IPv6 address that changes often. With this on, Zerodha sees the IPv4 address of this connection,
    /// which is the one to whitelist. The WebSocket is not affected (market data is not restricted by IP).
    /// </summary>
    public bool ForceIPv4 { get; set; } = true;

    /// <summary>
    /// Optional HTTP proxy for the Zerodha REST calls, for example "http://203.0.113.10:3128" or
    /// "http://user:password@203.0.113.10:3128". Use it to send the orders from a server with a fixed IP address, and
    /// whitelist that address. Empty means no proxy.
    /// </summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// Which WebSocket supplies the live prices. False (the default): the Sharekhan stream, with the Zerodha stream
    /// as the backup (see FeedFallback). True: the Zerodha stream only, for the price scan and for watching; the
    /// Sharekhan stream is not opened at all. Orders are not affected by this setting. Needs Zerodha to be enabled,
    /// and the paid Kite Connect plan, which is the one that includes live market data.
    /// </summary>
    public bool UseZerodhaWebSocket { get; set; } = true;

    /// <summary>
    /// When true (the default) and UseZerodhaWebSocket is false, the Kite WebSocket supplies live prices for the
    /// followed option(s) if the Sharekhan stream fails, so the strategy keeps running. Nothing is connected to
    /// Zerodha's stream unless that happens. Kite's streaming is part of the paid Kite Connect plan; the free
    /// Personal plan has no market data.
    /// </summary>
    public bool FeedFallback { get; set; } = true;

    /// <summary>
    /// How many times in a row the Sharekhan stream may fail to reconnect before the Zerodha WebSocket takes over
    /// (the retries wait 2s, 4s, ...). 0 switches at the first failure. Only used when FeedFallback is on;
    /// without a backup the Sharekhan stream keeps trying 5 times, as before.
    /// </summary>
    public int FeedSwitchAfterFailures { get; set; } = 2;

    /// <summary>
    /// A Sharekhan stream that connects but sends no price at all for this many seconds is treated as failed, and
    /// the Zerodha WebSocket takes over (during the price scan as well as while watching). The scan itself never
    /// waits longer than its own ScanSeconds. 0 means never switch just because Sharekhan is quiet; only errors
    /// switch, and a scan that saw nothing still falls back to Zerodha. Only used when FeedFallback is on.
    /// </summary>
    public int FeedSilenceSeconds { get; set; } = 15;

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

        if (!string.IsNullOrWhiteSpace(Proxy) &&
            !(Uri.TryCreate(Proxy.Trim(), UriKind.Absolute, out Uri? proxyUri) &&
              (proxyUri.Scheme == Uri.UriSchemeHttp || proxyUri.Scheme == Uri.UriSchemeHttps) &&
              !string.IsNullOrEmpty(proxyUri.Host)))
        {
            return "Zerodha Proxy must look like http://host:port (or http://user:password@host:port).";
        }

        if (FeedSwitchAfterFailures < 0)
        {
            return "Zerodha FeedSwitchAfterFailures must be 0 or more.";
        }

        if (FeedSilenceSeconds < 0)
        {
            return "Zerodha FeedSilenceSeconds must be 0 or more.";
        }

        return null;
    }
}