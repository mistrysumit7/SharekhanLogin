using System.Text;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Static settings. Values come from appsettings.json ("Sharekhan" section) and can be overridden with
/// SHAREKHAN_* environment variables (handy so real keys never get committed).
/// </summary>
public sealed class SharekhanOptions
{
    /// <summary>Your API key.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Your "Secure Key" (the sample calls it secretKey). Used to decrypt/encrypt the request token.</summary>
    public string SecretKey { get; set; } = "";

    /// <summary>
    /// Your Sharekhan customer ID. The positions call needs it (Sharekhan's SDKs all take it as an input).
    /// If it is not set, the app asks for it at start-up.
    /// </summary>
    public string? CustomerId { get; set; }

    /// <summary>Only for vendor logins. Leave null for a normal customer login.</summary>
    public string? VendorKey { get; set; }

    /// <summary>null, 1005 or 1006 (the values listed in Sharekhan's sample README).</summary>
    public int? VersionId { get; set; }

    /// <summary>Sent with the login; the sample uses 12345.</summary>
    public int State { get; set; } = 12345;

    /// <summary>
    /// The redirect URL registered for your Sharekhan API app. The app listens here to capture the request token
    /// automatically, so it must be http://localhost or http://127.0.0.1 with a free port.
    /// </summary>
    public string RedirectUri { get; set; } = DefaultRedirectUri;

    /// <summary>How long to wait for the browser redirect before falling back to manual paste.</summary>
    public int CallbackTimeoutSeconds { get; set; } = 300;

    /// <summary>Optional. If set, the browser step is skipped and this token is exchanged directly.</summary>
    public string? RequestToken { get; set; }
    public string AccessToken { get; set; }

    /// <summary>Open the login URL in the default browser automatically.</summary>
    public bool OpenBrowser { get; set; } = true;

    /// <summary>Print the full access token to the console (it is masked by default).</summary>
    public bool PrintAccessToken { get; set; } = true;

    /// <summary>
    /// NSE stocks to stream live after login, comma separated: symbols (RELIANCE), scrip codes (2885) or keys (NC2885).
    /// If not set, the app asks at start-up (Enter skips streaming).
    /// </summary>
    public string? StreamSymbols { get; set; }

    /// <summary>What to stream: "ltp" (last traded price, the default) or "depth" (market depth), as in Sharekhan's samples.</summary>
    public string StreamFeed { get; set; } = "ltp";

    /// <summary>Text sent to keep the socket alive. Sharekhan's Python SDK uses "ping". Set to "" to turn the heartbeat off.</summary>
    public string? HeartbeatMessage { get; set; } = "ping";

    /// <summary>Seconds between heartbeats (the Python SDK uses 30).</summary>
    public int HeartbeatSeconds { get; set; } = 30;

    /// <summary>NIFTY options strategy settings (the "Strategy" object inside the "Sharekhan" section).</summary>
    public StrategySettings Strategy { get; set; } = new();

    /// <summary>Optional: mirror every buy/sell placed on Sharekhan into a Zerodha (Kite) account.</summary>
    public ZerodhaSettings Zerodha { get; set; } = new();

    public bool HasCustomerId => !IsMissing(CustomerId);

    private const string DefaultRedirectUri = "http://localhost:5000/callback";
    private const int DefaultCallbackTimeoutSeconds = 300;
    private const string ConfigFileName = "appsettings.json";
    private const string SectionName = "Sharekhan";

    public static SharekhanOptions Load()
    {
        var options = new SharekhanOptions();

        string path = Path.Combine(AppContext.BaseDirectory, ConfigFileName);
        if (File.Exists(path))
        {
            var documentOptions = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), documentOptions);

            if (document.RootElement.TryGetProperty(SectionName, out JsonElement section))
            {
                var serializerOptions = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                options = section.Deserialize<SharekhanOptions>(serializerOptions) ?? options;
            }
        }

        ApplyEnvironmentOverrides(options);

        options.ApiKey = (options.ApiKey ?? "").Trim();
        options.SecretKey = (options.SecretKey ?? "").Trim();
        options.CustomerId = string.IsNullOrWhiteSpace(options.CustomerId) ? null : options.CustomerId.Trim();
        options.VendorKey = string.IsNullOrWhiteSpace(options.VendorKey) ? null : options.VendorKey.Trim();
        options.RequestToken = string.IsNullOrWhiteSpace(options.RequestToken) ? null : options.RequestToken.Trim();
        options.RedirectUri = string.IsNullOrWhiteSpace(options.RedirectUri) ? DefaultRedirectUri : options.RedirectUri.Trim();
        if (options.CallbackTimeoutSeconds <= 0)
        {
            options.CallbackTimeoutSeconds = DefaultCallbackTimeoutSeconds;
        }
        options.StreamSymbols = string.IsNullOrWhiteSpace(options.StreamSymbols) ? null : options.StreamSymbols.Trim();
        options.StreamFeed = string.IsNullOrWhiteSpace(options.StreamFeed) ? "ltp" : options.StreamFeed.Trim().ToLowerInvariant();
        if (options.HeartbeatSeconds <= 0)
        {
            options.HeartbeatSeconds = 30;
        }

        options.Strategy ??= new StrategySettings();

        options.Zerodha ??= new ZerodhaSettings();
        options.Zerodha.ApiKey = (options.Zerodha.ApiKey ?? "").Trim();
        options.Zerodha.ApiSecret = (options.Zerodha.ApiSecret ?? "").Trim();
        options.Zerodha.AccessToken = string.IsNullOrWhiteSpace(options.Zerodha.AccessToken) ? null : options.Zerodha.AccessToken.Trim();
        options.Zerodha.Product = (options.Zerodha.Product ?? "").Trim().ToUpperInvariant();
        options.Zerodha.OrderType = (options.Zerodha.OrderType ?? "").Trim().ToUpperInvariant();

        return options;
    }

    /// <summary>Throws InvalidOperationException with a readable message if the settings can't work.</summary>
    public void Validate()
    {
        string? zerodhaProblem = Zerodha.Validate();
        if (zerodhaProblem is not null)
        {
            throw new InvalidOperationException(zerodhaProblem);
        }

        if (IsMissing(ApiKey))
        {
            throw new InvalidOperationException(
                "ApiKey is not set. Put your API key in appsettings.json or the SHAREKHAN_API_KEY environment variable.");
        }

        if (IsMissing(SecretKey))
        {
            throw new InvalidOperationException(
                "SecretKey is not set. Put your Secure Key in appsettings.json or the SHAREKHAN_SECRET_KEY environment variable.");
        }

        int keyBytes = Encoding.UTF8.GetByteCount(SecretKey);
        if (keyBytes != 16 && keyBytes != 24 && keyBytes != 32)
        {
            throw new InvalidOperationException(
                $"SecretKey is {keyBytes} bytes long, but AES needs 16, 24 or 32 (Sharekhan secure keys are normally 32 characters). " +
                "Check for a truncated copy or stray characters.");
        }
    }

    private static bool IsMissing(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith("enter-your", StringComparison.OrdinalIgnoreCase);

    private static void ApplyEnvironmentOverrides(SharekhanOptions options)
    {
        options.Zerodha ??= new ZerodhaSettings();

        string? apiKey = Env("SHAREKHAN_API_KEY");
        if (apiKey != null) options.ApiKey = apiKey;

        string? secretKey = Env("SHAREKHAN_SECRET_KEY");
        if (secretKey != null) options.SecretKey = secretKey;

        string? customerId = Env("SHAREKHAN_CUSTOMER_ID");
        if (customerId != null) options.CustomerId = customerId;

        string? vendorKey = Env("SHAREKHAN_VENDOR_KEY");
        if (vendorKey != null) options.VendorKey = vendorKey;

        string? redirectUri = Env("SHAREKHAN_REDIRECT_URI");
        if (redirectUri != null) options.RedirectUri = redirectUri;

        string? requestToken = Env("SHAREKHAN_REQUEST_TOKEN");
        if (requestToken != null) options.RequestToken = requestToken;

        string? streamSymbols = Env("SHAREKHAN_STREAM_SYMBOLS");
        if (streamSymbols != null) options.StreamSymbols = streamSymbols;

        string? versionId = Env("SHAREKHAN_VERSION_ID");
        if (versionId != null && int.TryParse(versionId, out int parsedVersion)) options.VersionId = parsedVersion;

        string? zerodhaKey = Env("ZERODHA_API_KEY");
        if (zerodhaKey != null) options.Zerodha.ApiKey = zerodhaKey;

        string? zerodhaSecret = Env("ZERODHA_API_SECRET");
        if (zerodhaSecret != null) options.Zerodha.ApiSecret = zerodhaSecret;

        string? zerodhaToken = Env("ZERODHA_ACCESS_TOKEN");
        if (zerodhaToken != null) options.Zerodha.AccessToken = zerodhaToken;

        string? state = Env("SHAREKHAN_STATE");
        if (state != null && int.TryParse(state, out int parsedState)) options.State = parsedState;
    }

    private static string? Env(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}