using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharekhanLogin;

/// <summary>
/// Settings for the Motilal Oswal (MOFSL Trading API) mirror: "Motilal" object inside the "Sharekhan" section of
/// appsettings.json (or a top-level "Motilal" object). Environment variables override the file:
/// MOTILAL_API_KEY, MOTILAL_AUTH_TOKEN, MOTILAL_API_SECRET.
/// The mirror only looks up the option contract and places/cancels orders (plus a position-book read before a sell);
/// it never opens a WebSocket.
/// </summary>
public sealed class MotilalConfig
{
    /// <summary>Opt-in. When true, every Sharekhan buy/sell is repeated in the Motilal Oswal account.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>When true the Motilal order is only printed, never sent (the strategy's own DryRun also applies).</summary>
    public bool DryRun { get; set; } = false;

    /// <summary>Lots to trade on Motilal Oswal. Null means the same number of lots as the Sharekhan strategy.</summary>
    public int? Lots { get; set; }

    /// <summary>The API key of your app (Motilal API portal, "My Apps"). Env: MOTILAL_API_KEY.</summary>
    public string ApiKey { get; set; } = "qLdpaOduaUFktKQd";

    /// <summary>
    /// Optional. The auth token returned after the portal login (valid until about 6 AM the next morning). Paste today's
    /// token here (the app prints it after every sign-in; env: MOTILAL_AUTH_TOKEN) to skip the browser login.
    /// </summary>
    public string AuthToken { get; set; } = "f9fe65b324c348b1bee7719c3a1dd486_M";

    /// <summary>
    /// Optional. Your API secret key (env: MOTILAL_API_SECRET). When set, the app also calls "get access token" after the
    /// sign-in and sends the "apisecretkey" and "accesstoken" headers, which the API documentation lists as mandatory.
    /// </summary>
    public string ApiSecretKey { get; set; } = "3124dbd5-d1cc-4dc0-8708-fe18bada0141";

    public string BaseUrl { get; set; } = "https://openapi.motilaloswal.com";

    /// <summary>The portal login page; the API key is added as ?apikey=.</summary>
    public string LoginUrl { get; set; } = "https://invest.motilaloswal.com/OpenAPI/Login.aspx";

    /// <summary>Product type for the orders: NORMAL (carry-forward / normal) or VALUEPLUS (intraday).</summary>
    public string Product { get; set; } = "NORMAL";

    /// <summary>Order tag (up to 10 letters/digits) so the orders can be recognised in the order book. Empty = none.</summary>
    public string Tag { get; set; } = "SKMIRROR";

    // --- Request headers the API insists on (taken from your sample app). Put your real values here. ---
    public string ClientLocalIp { get; set; } = "192.168.1.2";
    public string ClientPublicIp { get; set; } = "122.176.23.45";
    public string MacAddress { get; set; } = "00:11:22:33:44:55";
    public string SourceId { get; set; } = "WEB";

    /// <summary>
    /// The "vendorinfo" header: your Motilal client code. Motilal's request-format page lists it as mandatory on every
    /// request, so set it if the server refuses your token. Leave empty to send no such header.
    /// </summary>
    public string VendorInfo { get; set; } = "";

    /// <summary>
    /// When true (the default) every Motilal call goes out over IPv4 only. Motilal accepts orders only from the IP
    /// addresses you registered in its API portal (usually one IPv4 address); a computer with IPv6 would otherwise
    /// reach Motilal from an IPv6 address that is not registered.
    /// </summary>
    public bool ForceIPv4 { get; set; } = true;

    /// <summary>
    /// Only used when the sign-in is refused: the address that returns your public IPv4 address as plain text. The app then
    /// retries the check with your real IP/MAC in the headers, to find out whether the placeholder values are the problem.
    /// </summary>
    public string PublicIpLookupUrl { get; set; } = "https://api.ipify.org";

    // --- Endpoints: the versions in Motilal's current API documentation (place/cancel v2, position book v4). ---
    // The older v1 paths (/rest/trans/v1/placeorder, /rest/trans/v1/cancelorder, /rest/book/v1/getposition) are what the
    // sample app used; if Motilal refuses the new ones with "Invalid Token", the sign-in check tries the old ones too.
    public string PlaceOrderPath { get; set; } = "/rest/trans/v2/placeorder";
    public string CancelOrderPath { get; set; } = "/rest/trans/v2/cancelorder";
    public string PositionPath { get; set; } = "/rest/book/v4/getposition";
    public string ScripPath { get; set; } = "/rest/report/v3/getscripsbyexchangename";
    public string ScripCsvPath { get; set; } = "/getscripmastercsv";
    public string AccessTokenPath { get; set; } = "/rest/login/v1/getaccesstoken";

    /// <summary>Set to true if the position book reports quantities in lots instead of units (contracts).</summary>
    public bool PositionInLots { get; set; } = false;

    /// <summary>Where today's token is remembered between runs.</summary>
    public string TokenCachePath { get; set; } = "motilal_token.json";

    public string? Validate()
    {
        if (Lots is <= 0) return "Motilal Lots must be positive (or leave it unset to use the strategy's Lots).";
        if (string.IsNullOrWhiteSpace(ApiKey)) return "Motilal ApiKey is empty (set Motilal:ApiKey or the MOTILAL_API_KEY environment variable).";
        if (string.IsNullOrWhiteSpace(BaseUrl)) return "Motilal BaseUrl is empty.";
        if (!Regex.IsMatch(Tag ?? "", "^[A-Za-z0-9]{0,10}$")) return "Motilal Tag must be at most 10 letters or digits.";
        return null;
    }

    public static MotilalConfig Load(string fileName = "appsettings.json")
    {
        MotilalConfig cfg = new();

        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, fileName);
            if (!File.Exists(path)) path = Path.Combine(Directory.GetCurrentDirectory(), fileName);

            if (File.Exists(path))
            {
                var docOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), docOptions);

                JsonElement section = default;
                bool found =
                    (TryGetIgnoreCase(doc.RootElement, "Sharekhan", out JsonElement sk) && TryGetIgnoreCase(sk, "Motilal", out section)) ||
                    TryGetIgnoreCase(doc.RootElement, "Motilal", out section);

                if (found && section.ValueKind == JsonValueKind.Object)
                {
                    var options = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    };
                    cfg = section.Deserialize<MotilalConfig>(options) ?? new MotilalConfig();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Motilal: could not read the Motilal settings from {fileName}: {ex.Message}");
        }

        if (Env("MOTILAL_API_KEY") is { } key) cfg.ApiKey = key;
        if (Env("MOTILAL_AUTH_TOKEN") is { } token) cfg.AuthToken = token;
        if (Env("MOTILAL_API_SECRET") is { } secret) cfg.ApiSecretKey = secret;
        cfg.AuthToken = MotilalClient.ExtractToken(cfg.AuthToken);

        return cfg;
    }

    private static string? Env(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryGetIgnoreCase(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in parent.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}

/// <summary>One NSE F&amp;O option from Motilal Oswal's scrip master.</summary>
internal sealed record MotilalOption(long ScripCode, string Name, string Type, decimal Strike, DateTime Expiry, int MarketLot);

internal sealed record MotilalPosition(long ScripCode, string Exchange, decimal Bought, decimal Sold);

/// <summary>An answer from the API: status SUCCESS, or an error with Motilal's error code (MOxxxx) and message.</summary>
internal sealed class MotilalReply
{
    public bool Ok { get; init; }
    public string Status { get; init; } = "";
    public string Message { get; init; } = "";
    public string ErrorCode { get; init; } = "";
    public int HttpStatus { get; init; }
    public JsonElement Root { get; init; }

    public string Describe() =>
        (ErrorCode.Length > 0 ? ErrorCode + ": " : "") + (Message.Length > 0 ? Message : Status.Length > 0 ? Status : "no message") +
        (ErrorCode == "MO2035" || Regex.IsMatch(Message, "unauthori[sz]ed ip", RegexOptions.IgnoreCase)
            ? " (Motilal only accepts requests from IP addresses registered in its API portal: My APIs > IP Whitelist. " +
              "Register this computer's public IPv4 address, or turn on a proxy/VPN with a fixed one.)"
            : "");

    /// <summary>Token missing / expired / not logged in: a new login can fix it.</summary>
    public bool IsExpiredSession() =>
        ErrorCode is "MO8001" or "MO8002" or "MO8003" or "MO1011" or "MO2007" ||
        Regex.IsMatch(Message, "token|expired|not login|session", RegexOptions.IgnoreCase);

    /// <summary>The request itself is refused (API key, secret, or IP address): logging in again will not help.</summary>
    public bool IsRejectedSetup() =>
        ErrorCode is "MO1004" or "MO2005" or "MO2006" or "MO2035" or "MO2009" or "MO2010" or "MO2000";
}

/// <summary>Thin client for the Motilal Oswal trading API: scrip master, place/cancel order, position book.</summary>
internal sealed class MotilalClient
{
    private readonly MotilalConfig _cfg;
    private readonly HttpClient _http;

    public MotilalClient(MotilalConfig cfg)
    {
        _cfg = cfg;
        _http = cfg.ForceIPv4
            ? new HttpClient(new SocketsHttpHandler { ConnectCallback = ConnectIPv4Async }) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Connects over IPv4 only: only IPv4 addresses are looked up, so an IPv6 address is never tried.</summary>
    private static async ValueTask<Stream> ConnectIPv4Async(SocketsHttpConnectionContext context, CancellationToken token)
    {
        System.Net.IPAddress[] addresses = await System.Net.Dns.GetHostAddressesAsync(
            context.DnsEndPoint.Host, System.Net.Sockets.AddressFamily.InterNetwork, token);
        if (addresses.Length == 0)
        {
            throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
        }

        var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
        { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Accepts the token in any of the forms it is handy to copy: the bare token, or the whole address Motilal redirects to
    /// (https://.../callback/?authtoken=XXXX&amp;state=...), from which only the authtoken value is taken.
    /// </summary>
    public static string ExtractToken(string? text)
    {
        string value = (text ?? "").Trim().Trim('"', '\'');
        Match match = Regex.Match(value, @"[?&#]authtoken=([^&\s#]+)", RegexOptions.IgnoreCase);
        return match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : value;
    }

    /// <summary>Current auth token; changes when the app signs in again.</summary>
    public string AuthToken { get; set; } = "";

    /// <summary>Returned by "get access token" when an API secret key is configured.</summary>
    public string AccessToken { get; private set; } = "";

    /// <summary>Used only by the sign-in diagnosis: send these IP/MAC values instead of the configured ones.</summary>
    public (string PublicIp, string LocalIp, string Mac)? ClientInfoOverride { get; set; }

    // ----------------------------------------------------------------------------------------------------------------
    // Requests
    // ----------------------------------------------------------------------------------------------------------------

    private HttpRequestMessage Build(HttpMethod method, string pathAndQuery, object? body)
    {
        var request = new HttpRequestMessage(method, _cfg.BaseUrl.TrimEnd('/') + pathAndQuery);
        void H(string name, string value) => request.Headers.TryAddWithoutValidation(name, value);

        H("Accept", "application/json");
        H("User-Agent", "MOSL/V.1.1.0");
        H("Authorization", AuthToken);
        H("ApiKey", _cfg.ApiKey);
        H("ClientLocalIp", ClientInfoOverride?.LocalIp ?? _cfg.ClientLocalIp);
        H("ClientPublicIp", ClientInfoOverride?.PublicIp ?? _cfg.ClientPublicIp);
        H("MacAddress", ClientInfoOverride?.Mac ?? _cfg.MacAddress);
        H("SourceId", _cfg.SourceId);
        H("osname", "Windows 10");
        H("osversion", "10.0.19041");
        H("devicemodel", "AHV");
        H("manufacturer", "DELL");
        H("productname", "Your Product Name");
        H("productversion", "1.0.0");
        H("installedappid", "AppID123");
        H("browsername", "Chrome");
        H("browserversion", "105.0");

        if (!string.IsNullOrWhiteSpace(_cfg.ApiSecretKey)) H("apisecretkey", _cfg.ApiSecretKey);
        if (!string.IsNullOrWhiteSpace(AccessToken)) H("accesstoken", AccessToken);
        if (!string.IsNullOrWhiteSpace(_cfg.VendorInfo)) H("vendorinfo", _cfg.VendorInfo);

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return request;
    }

    private async Task<MotilalReply> PostAsync(string path, object? body, int timeoutSeconds = 30)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using HttpRequestMessage request = Build(HttpMethod.Post, path, body ?? new { });
        using HttpResponseMessage response = await _http.SendAsync(request, cts.Token);
        string text = await response.Content.ReadAsStringAsync(cts.Token);
        return Parse(text, (int)response.StatusCode);
    }

    private static MotilalReply Parse(string text, int httpStatus)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement root = doc.RootElement.Clone();
            string status = JsonLoose.Text(JsonLoose.Prop(root, "status")) ?? "";
            string message = JsonLoose.Text(JsonLoose.Prop(root, "message")) ?? "";
            string code = JsonLoose.Text(JsonLoose.Prop(root, "errorcode")) ?? "";
            bool ok = status.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase) && httpStatus is >= 200 and < 300;
            return new MotilalReply { Ok = ok, Status = status, Message = message, ErrorCode = code, HttpStatus = httpStatus, Root = root };
        }
        catch (JsonException)
        {
            string snippet = text.Length > 200 ? text[..200] : text;
            return new MotilalReply { Ok = false, Status = "ERROR", Message = $"HTTP {httpStatus}: {snippet.Trim()}", HttpStatus = httpStatus };
        }
    }

    /// <summary>
    /// What a request carries, with the secrets shortened (first 4 and last 2 characters), for the sign-in diagnosis.
    /// </summary>
    public string DescribeRequest()
    {
        static string Mask(string v) => v.Length <= 8 ? new string('*', v.Length) : $"{v[..4]}...{v[^2..]} ({v.Length} characters)";
        return string.Join(Environment.NewLine, new[]
        {
            $"    server        : {_cfg.BaseUrl}",
            $"    Authorization : {(AuthToken.Length == 0 ? "(empty)" : Mask(AuthToken))}",
            $"    ApiKey        : {(_cfg.ApiKey.Length == 0 ? "(empty)" : Mask(_cfg.ApiKey))}",
            $"    apisecretkey  : {(string.IsNullOrWhiteSpace(_cfg.ApiSecretKey) ? "not set" : "set")}",
            $"    accesstoken   : {(string.IsNullOrWhiteSpace(AccessToken) ? "none (not requested)" : "set")}",
            $"    vendorinfo    : {(string.IsNullOrWhiteSpace(_cfg.VendorInfo) ? "not set (the docs call it mandatory: your client code)" : _cfg.VendorInfo)}",
            $"    ClientPublicIp: {ClientInfoOverride?.PublicIp ?? _cfg.ClientPublicIp}   ClientLocalIp: {ClientInfoOverride?.LocalIp ?? _cfg.ClientLocalIp}   MacAddress: {ClientInfoOverride?.Mac ?? _cfg.MacAddress}",
            $"    SourceId      : {_cfg.SourceId}"
        });
    }

    /// <summary>Best-effort real IP/MAC of this computer (public IPv4 from <see cref="MotilalConfig.PublicIpLookupUrl"/>). Null if unknown.</summary>
    public async Task<(string PublicIp, string LocalIp, string Mac, bool PublicIpFound)?> DetectClientInfoAsync()
    {
        string? publicIp = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            string text = (await _http.GetStringAsync(_cfg.PublicIpLookupUrl, cts.Token)).Trim();
            if (System.Net.IPAddress.TryParse(text, out System.Net.IPAddress? parsed))
            {
                publicIp = parsed.ToString();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
        }

        string? localIp = null;
        try
        {
            // Connecting a UDP socket sends nothing; it only makes the OS pick the local address it would use.
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            socket.Connect("203.0.113.1", 9);
            localIp = (socket.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString();
        }
        catch (System.Net.Sockets.SocketException)
        {
        }

        string? mac = null;
        try
        {
            var nic = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback &&
                            n.GetPhysicalAddress().GetAddressBytes().Length == 6)
                .FirstOrDefault();
            if (nic is not null)
            {
                mac = string.Join(":", nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
        }

        return publicIp is null && localIp is null && mac is null
            ? null
            : (publicIp ?? _cfg.ClientPublicIp, localIp ?? _cfg.ClientLocalIp, mac ?? _cfg.MacAddress, publicIp is not null);
    }

    /// <summary>"Get access token": only used when an API secret key is configured.</summary>
    public async Task<MotilalReply> GetAccessTokenAsync()
    {
        MotilalReply reply = await PostAsync(_cfg.AccessTokenPath, null);
        if (reply.Ok)
        {
            AccessToken = JsonLoose.Text(JsonLoose.Prop(reply.Root, "accesstoken")) ?? "";
        }

        return reply;
    }

    /// <summary>The position book: this is both the session check and the "how much do I hold" read before a sell.</summary>
    public async Task<(MotilalReply Reply, List<MotilalPosition> Rows)> GetPositionsAsync(string? pathOverride = null)
    {
        MotilalReply reply = await PostAsync(pathOverride ?? _cfg.PositionPath, new { clientcode = "" });
        var rows = new List<MotilalPosition>();

        if (reply.Ok && JsonLoose.Prop(reply.Root, "data") is { ValueKind: JsonValueKind.Array } data)
        {
            foreach (JsonElement row in data.EnumerateArray())
            {
                long code = JsonLoose.Long(JsonLoose.Prop(row, "symboltoken")) ?? JsonLoose.Long(JsonLoose.Prop(row, "scripcode")) ?? 0;
                if (code == 0)
                {
                    continue;
                }

                rows.Add(new MotilalPosition(
                    code,
                    JsonLoose.Text(JsonLoose.Prop(row, "exchange")) ?? "",
                    JsonLoose.Number(JsonLoose.Prop(row, "buyquantity")) ?? 0m,
                    JsonLoose.Number(JsonLoose.Prop(row, "sellquantity")) ?? 0m));
            }
        }

        return (reply, rows);
    }

    /// <summary>Places a LIMIT order for <paramref name="lots"/> lots. Returns the reply and the unique order id.</summary>
    public async Task<(MotilalReply Reply, string? OrderId)> PlaceOrderAsync(
        long scripCode, bool buy, int lots, decimal price)
    {
        var body = new Dictionary<string, object>
        {
            ["clientcode"] = "",
            ["exchange"] = "NSEFO",
            ["symboltoken"] = scripCode,
            ["buyorsell"] = buy ? "BUY" : "SELL",
            ["ordertype"] = "LIMIT",
            ["producttype"] = _cfg.Product,
            ["orderduration"] = "DAY",
            ["price"] = price,
            ["quantityinlot"] = lots,
            ["disclosedquantity"] = 0,
            ["amoorder"] = "N"
        };

        if (!string.IsNullOrWhiteSpace(_cfg.Tag))
        {
            body["tag"] = _cfg.Tag;
        }

        MotilalReply reply = await PostAsync(_cfg.PlaceOrderPath, body);
        string? id = JsonLoose.Text(JsonLoose.Prop(reply.Root, "uniqueorderid"))
                     ?? JsonLoose.Text(JsonLoose.Prop(JsonLoose.Prop(reply.Root, "data") ?? default, "uniqueorderid"));
        return (reply, id);
    }

    public Task<MotilalReply> CancelOrderAsync(string uniqueOrderId) =>
        PostAsync(_cfg.CancelOrderPath, new { clientcode = "", uniqueorderid = uniqueOrderId });

    // ----------------------------------------------------------------------------------------------------------------
    // Scrip master: every NSE F&O contract, from which only the options of one underlying are kept.
    // ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Loads the options of <paramref name="underlying"/> from the NSEFO scrip master: first the JSON list, and if that is
    /// not usable, the CSV file. Returns null (after saying why through <paramref name="note"/>) if neither works.
    /// </summary>
    public async Task<(List<MotilalOption> Options, int TotalRows)?> LoadOptionsAsync(string underlying, Action<string> note)
    {
        try
        {
            var result = await LoadJsonAsync(underlying, note);
            if (result is { Options.Count: > 0 })
            {
                return result;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
        {
            note($"the JSON scrip list failed ({ex.Message})");
        }

        note("trying the CSV scrip master instead");
        try
        {
            var result = await LoadCsvAsync(underlying, note);
            if (result is { Options.Count: > 0 })
            {
                return result;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            note($"the CSV scrip master failed ({ex.Message})");
        }

        return null;
    }

    private async Task<(List<MotilalOption> Options, int TotalRows)?> LoadJsonAsync(string underlying, Action<string> note)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        using HttpRequestMessage request = Build(HttpMethod.Post, _cfg.ScripPath, new { clientcode = "", exchangename = "NSEFO" });
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using Stream stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

        JsonElement root = doc.RootElement;
        JsonElement? data = root.ValueKind == JsonValueKind.Array ? root : JsonLoose.Prop(root, "data");
        if (data is not { ValueKind: JsonValueKind.Array } rows)
        {
            note($"the JSON scrip list was not usable ({JsonLoose.Text(JsonLoose.Prop(root, "errorcode")) ?? ""} {JsonLoose.Text(JsonLoose.Prop(root, "message")) ?? "no rows"})".Replace("(  ", "("));
            return null;
        }

        var options = new List<MotilalOption>();
        int total = 0;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            total++;
            MotilalOption? option = ToOption(name => JsonLoose.Text(JsonLoose.Prop(row, name)), underlying);
            if (option is not null)
            {
                options.Add(option);
            }
        }

        return (options, total);
    }

    private async Task<(List<MotilalOption> Options, int TotalRows)?> LoadCsvAsync(string underlying, Action<string> note)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        using HttpRequestMessage request = Build(HttpMethod.Get, $"{_cfg.ScripCsvPath}?name=NSEFO", null);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            note($"the CSV scrip master answered HTTP {(int)response.StatusCode}");
            return null;
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        string? header = await reader.ReadLineAsync(cts.Token);
        if (header is null)
        {
            return null;
        }

        string[] columns = SplitCsv(header).Select(c => c.Trim().ToLowerInvariant()).ToArray();
        var options = new List<MotilalOption>();
        int total = 0;

        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            total++;
            string[] cells = SplitCsv(line);
            MotilalOption? option = ToOption(name =>
            {
                int i = Array.IndexOf(columns, name);
                return i >= 0 && i < cells.Length ? cells[i].Trim() : null;
            }, underlying);

            if (option is not null)
            {
                options.Add(option);
            }
        }

        return (options, total);
    }

    private static string[] SplitCsv(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;

        foreach (char c in line)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (c == ',' && !quoted)
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        cells.Add(current.ToString());
        return cells.ToArray();
    }

    /// <summary>Turns one scrip-master row into an option of the wanted underlying, or null for anything else.</summary>
    internal static MotilalOption? ToOption(Func<string, string?> get, string underlying)
    {
        string? type = NormalizeType(get("optiontype"));
        if (type is null)
        {
            return null;
        }

        if (!NameIs(get("scripshortname"), underlying) && !NameIs(get("scripname"), underlying) && !NameIs(get("scripfullname"), underlying))
        {
            return null;
        }

        if (!long.TryParse(get("scripcode"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long code))
        {
            return null;
        }

        if (!decimal.TryParse(get("strikeprice"), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal strike))
        {
            return null;
        }

        DateTime? expiry = ParseExpiry(get("expirydate"));
        if (expiry is null)
        {
            return null;
        }

        _ = int.TryParse(get("marketlot"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int lot);
        string name = get("scripname") ?? get("scripshortname") ?? code.ToString(CultureInfo.InvariantCulture);
        return new MotilalOption(code, name, type, strike, expiry.Value.Date, lot);
    }

    /// <summary>"NIFTY", "NIFTY 24100 CE ..." and "NIFTY26DEC..." belong to NIFTY; "NIFTYNXT50" and "BANKNIFTY" do not.</summary>
    private static bool NameIs(string? name, string underlying) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.TrimStart().StartsWith(underlying, StringComparison.OrdinalIgnoreCase) &&
        (name.TrimStart().Length == underlying.Length || !char.IsLetter(name.TrimStart()[underlying.Length]));

    private static string? NormalizeType(string? text) => (text ?? "").Trim().ToUpperInvariant() switch
    {
        "CE" or "CALL" or "C" => "CE",
        "PE" or "PUT" or "P" => "PE",
        _ => null
    };

    private static readonly string[] DateFormats =
    {
        "dd-MMM-yyyy", "dd-MMM-yy", "dd-MM-yyyy", "yyyy-MM-dd", "dd/MM/yyyy", "dd MMM yyyy", "ddMMMyyyy", "yyyy-MM-ddTHH:mm:ss",
        "dd-MMM-yyyy HH:mm:ss", "yyyy/MM/dd", "MM/dd/yyyy"
    };

    /// <summary>
    /// Expiry as text ("30-Dec-2026", "2026-12-30") or as a number. The JSON list gives a number of seconds; NSE counts them
    /// from 1 January 1980, a Unix timestamp counts from 1970, so the reading that lands on a plausible expiry is used.
    /// </summary>
    internal static DateTime? ParseExpiry(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) && seconds > 100_000_000)
        {
            DateTime today = DateTime.Today;
            DateTime nse = new DateTime(1980, 1, 1).AddSeconds(seconds).Date;
            DateTime unix = DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(TimeSpan.FromHours(5.5)).Date;

            bool Plausible(DateTime d) => d >= today.AddDays(-2) && d <= today.AddDays(800);
            if (Plausible(nse)) return nse;
            if (Plausible(unix)) return unix;
            return nse; // an old contract: still a date, it will simply not match anything we look for
        }

        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime exact))
        {
            return exact.Date;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed) ? parsed.Date : null;
    }
}

/// <summary>Small helpers for reading loosely typed JSON (numbers that arrive as text, names in any case).</summary>
internal static class JsonLoose
{
    public static JsonElement? Prop(JsonElement? element, string name)
    {
        if (element is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (JsonProperty property in obj.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }
        }

        return null;
    }

    public static string? Text(JsonElement? element) => element?.ValueKind switch
    {
        JsonValueKind.String => element.Value.GetString(),
        JsonValueKind.Number => element.Value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    public static decimal? Number(JsonElement? element) =>
        decimal.TryParse(Text(element), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value) ? value : null;

    public static long? Long(JsonElement? element) =>
        Number(element) is { } value ? (long)value : null;
}