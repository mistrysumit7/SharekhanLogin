// Shoonya.cs -- Shoonya (Finvasia) account support for SharekhanLogin. .NET 6+, no extra NuGet packages.
//
// CONTENTS
//   1. Models            MirrorOrder, MirrorResult, OptionQuote, IMirrorBroker
//   2. ShoonyaConfig     settings. Load() reads appsettings.json ("Sharekhan" > "Shoonya") and SHOONYA_* env vars
//   3. ShoonyaSymbols    builds a Shoonya option symbol, e.g. NIFTY09DEC26C24500
//   4. ShoonyaAuth       OAuth login: browser -> authorization code -> GenAcsTok -> token, cached per day
//   5. ShoonyaClient     REST helper: session check, option chain, place / cancel order, position book
//   6. ShoonyaMirror     low-level order sender (MKT -> LMT conversion).
//
// The strategy-facing wrapper (symbol lookup ahead of time, "sell only what this run bought", cancel of an
// unfilled buy) is ShoonyaOrderMirror in BrokerMirrors.cs; it plugs in next to ZerodhaMirror.
//
// Source: Shoonya docs (OAuth flow, API structure, Get Option Chain, Place Order, Cancel Order, Position Book).

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SharekhanLogin.Mirroring
{
    // ======================================================================
    // Common models
    // ======================================================================
    public enum Side { Buy, Sell }
    public enum OrderKind { Market, Limit, StopLossLimit }
    public enum ProductKind { Intraday, Delivery, Normal }   // MIS, CNC, NRML

    public enum SessionCheck { Valid, Expired, Unknown }

    public class MirrorOrder
    {
        public string Exchange { get; set; } = "NFO";

        // How Shoonya finds the contract. EITHER give ShoonyaSymbol directly (e.g. NIFTY09DEC26C24500),
        // OR give Underlying + Strike + OptionType + Expiry and the symbol is built and confirmed through the option chain.
        public string? ShoonyaSymbol { get; set; }
        public string Underlying { get; set; } = "NIFTY";
        public decimal Strike { get; set; }
        public string OptionType { get; set; } = "CE";       // CE / PE
        public DateTime? Expiry { get; set; }

        public int Quantity { get; set; }                     // total qty = lots * lot size
        public Side Side { get; set; }
        public OrderKind Kind { get; set; } = OrderKind.Market;
        public ProductKind Product { get; set; } = ProductKind.Normal;
        public decimal? Price { get; set; }
        public decimal? TriggerPrice { get; set; }
        public decimal? Ltp { get; set; }                     // reference price for MARKET -> LMT conversion
        public string Tag { get; set; } = "";                 // becomes Shoonya "remarks"
    }

    public class MirrorResult
    {
        public string Broker { get; set; } = "";
        public bool Success { get; set; }
        public string? OrderId { get; set; }
        public string? Error { get; set; }
        public override string ToString() =>
            Success ? $"[{Broker}] OK  orderId={OrderId}" : $"[{Broker}] FAIL {Error}";
    }

    public interface IMirrorBroker
    {
        string Name { get; }
        Task<MirrorResult> PlaceAsync(MirrorOrder order, CancellationToken ct = default);
    }

    public class OptionQuote
    {
        public string Tsym { get; set; } = "";
        public decimal Strike { get; set; }
        public string Type { get; set; } = "";   // CE / PE
        public string Token { get; set; } = "";
        public int LotSize { get; set; }         // "ls" in the option chain
        public decimal TickSize { get; set; }    // "ti" in the option chain
        public decimal Ltp { get; set; }         // only if the chain row carries "lp"
        public long Oi { get; set; }             // only if the chain row carries "oi"
        public DateTime? Expiry { get; set; }    // parsed from tsym when possible
        public override string ToString() => $"{Tsym} strike={Strike} {Type} lot={LotSize} token={Token}";
    }

    // ======================================================================
    // Config
    // ======================================================================
    public class ShoonyaConfig
    {
        /// <summary>Opt-in. When false (the default) nothing is sent to Shoonya.</summary>
        public bool Enabled { get; set; } = true;

        // --- login ---
        public string ClientId { get; set; } = "FN141766_U";      // your Shoonya API Client Id (env: SHOONYA_CLIENT_ID)
        public string SecretCode { get; set; } = "JrHC6HD8HnJKPo6acGPDJJ7obcIdyBrn5cMLHLzNgXxy0CB6OOBppeJO85Q6xkki";    // your Secret Code        (env: SHOONYA_SECRET)
        // MUST match the redirect URL registered for your Client Id. If it is http://localhost:PORT/..., the
        // code is captured automatically; otherwise you are asked to paste the redirected URL / code.
        public string RedirectUrl { get; set; } = "http://localhost:5000/callback";
        public string TokenCachePath { get; set; } = "shoonya_token.json";
        public int LoginTimeoutSeconds { get; set; } = 180;

        // --- session: filled by every login; you can also set them yourself to skip the browser login ---
        /// <summary>The Shoonya user id the access token belongs to (env: SHOONYA_USER_ID). Replaced by every new login.</summary>
        public string UserId { get; set; } = "FN141766";
        /// <summary>
        /// Optional. Shoonya access tokens last for one day. Paste today's token here (the app prints it after every
        /// sign-in; env: SHOONYA_ACCESS_TOKEN) and the browser login is skipped for as long as it still works.
        /// Empty or expired: the app signs in through the browser as before.
        /// </summary>
        public string AccessToken { get; set; } = "b678a4d99319794c8ac97d5713a4a9e3e7edbf9d5f2dc75803d6750978439c56";

        // --- API ---
        public string BaseUrl { get; set; } = "https://api.shoonya.com/NorenWClientAPI";
        // Shoonya's docs disagree: the OAuth-era pages say "Authorization: Bearer <token>", the older pages say
        // "jKey=<token>" inside the body. Sending both is accepted; ShoonyaClient.ValidateSessionAsync() also tries the
        // other style by itself and remembers the one that works.
        public bool SendJKeyInBody { get; set; } = true;

        // --- order behaviour ---
        /// <summary>NRML (carry forward) or MIS (intraday, auto square-off by the broker). Same meaning as Zerodha:Product.</summary>
        public string Product { get; set; } = "NRML";
        /// <summary>Lots to trade on Shoonya. Null means the same number of lots as the Sharekhan strategy.</summary>
        public int? Lots { get; set; }
        /// <summary>Print the Shoonya order instead of sending it. The strategy's own DryRun also forces this on.</summary>
        public bool DryRun { get; set; } = false;

        public string? AlgoId { get; set; }
        public decimal MarketBufferPct { get; set; } = 1.0m;
        public decimal TickSize { get; set; } = 0.05m;
        public int MaxOrdersPerSecond { get; set; } = 8;
        public int? MaxQtyPerOrder { get; set; }
        public int ChainStrikeCount { get; set; } = 10;      // "cnt" for GetOptionChain

        public ProductKind ToProductKind() => Product == "MIS" ? ProductKind.Intraday : ProductKind.Normal;

        /// <summary>Returns a readable problem description, or null if the settings are usable.</summary>
        public string? Validate()
        {
            if (!Enabled) return null;
            if (Product != "NRML" && Product != "MIS") return $"Shoonya Product must be NRML or MIS (got '{Product}').";
            if (Lots is <= 0) return "Shoonya Lots must be positive (or leave it unset to use the strategy's Lots).";
            if (!Uri.TryCreate(RedirectUrl, UriKind.Absolute, out _)) return $"Shoonya RedirectUrl is not a valid URL ('{RedirectUrl}').";
            return null;
        }

        /// <summary>
        /// Reads the "Shoonya" object from appsettings.json (inside the "Sharekhan" section, next to "Zerodha"; a top-level
        /// "Shoonya" object also works), then lets the environment variables SHOONYA_CLIENT_ID, SHOONYA_SECRET,
        /// SHOONYA_REDIRECT_URL, SHOONYA_ALGO_ID, SHOONYA_ACCESS_TOKEN and SHOONYA_USER_ID override it, so secrets never need to be in the file.
        /// </summary>
        public static ShoonyaConfig Load(string fileName = "appsettings.json")
        {
            ShoonyaConfig cfg = new();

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
                        (TryGetIgnoreCase(doc.RootElement, "Sharekhan", out JsonElement sk) && TryGetIgnoreCase(sk, "Shoonya", out section)) ||
                        TryGetIgnoreCase(doc.RootElement, "Shoonya", out section);

                    if (found && section.ValueKind == JsonValueKind.Object)
                    {
                        var options = new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true,
                            ReadCommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true
                        };
                        cfg = section.Deserialize<ShoonyaConfig>(options) ?? new ShoonyaConfig();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Shoonya: could not read the Shoonya settings from {fileName}: {ex.Message}");
            }

            if (Env("SHOONYA_CLIENT_ID") is { } clientId) cfg.ClientId = clientId;
            if (Env("SHOONYA_SECRET") is { } secret) cfg.SecretCode = secret;
            if (Env("SHOONYA_REDIRECT_URL") is { } redirect) cfg.RedirectUrl = redirect;
            if (Env("SHOONYA_ALGO_ID") is { } algo) cfg.AlgoId = algo;
            if (Env("SHOONYA_ACCESS_TOKEN") is { } token) cfg.AccessToken = token;
            if (Env("SHOONYA_USER_ID") is { } uid) cfg.UserId = uid;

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

    // ======================================================================
    // Symbols
    // ======================================================================
    public static class ShoonyaSymbols
    {
        /// <summary>
        /// Shoonya's option symbol: underlying + expiry (ddMMMyy) + C/P + strike, e.g. NIFTY09DEC26C24500.
        /// (Same pattern as the examples in Shoonya's docs: USDINR25NOV22C76, CRUDEOIL16NOV22P5400.)
        /// </summary>
        public static string Build(string underlying, DateTime expiry, string optionType, decimal strike)
        {
            string date = expiry.ToString("ddMMMyy", CultureInfo.InvariantCulture).ToUpperInvariant();
            string cp = optionType.Equals("PE", StringComparison.OrdinalIgnoreCase) ? "P" : "C";
            return $"{underlying.ToUpperInvariant()}{date}{cp}{strike.ToString("0.##", CultureInfo.InvariantCulture)}";
        }
    }

    // ======================================================================
    // Login (OAuth): authorize -> code -> GenAcsTok
    // ======================================================================
    public class ShoonyaAuth
    {
        private const string AuthorizeUrl = "https://api.shoonya.com/OAuthlogin/authorize/oauth";

        private readonly ShoonyaConfig _cfg;
        private readonly HttpClient _http;

        public ShoonyaAuth(ShoonyaConfig cfg, HttpClient? http = null)
        {
            _cfg = cfg;
            _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        }

        /// <summary>True when the last EnsureLoggedInAsync call reused the token saved earlier today.</summary>
        public bool UsedCachedToken { get; private set; }

        private class TokenCache { public string Token { get; set; } = ""; public string Uid { get; set; } = ""; public string Date { get; set; } = ""; }

        /// <summary>
        /// Uses today's saved token if there is one, otherwise runs the interactive login. Fills cfg.AccessToken / cfg.UserId.
        /// A saved token is only a date check; confirm it with ShoonyaClient.ValidateSessionAsync() before trading.
        /// </summary>
        public async Task<bool> EnsureLoggedInAsync(bool forceFresh = false, CancellationToken ct = default)
        {
            UsedCachedToken = false;
            string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!forceFresh && File.Exists(_cfg.TokenCachePath))
            {
                try
                {
                    TokenCache? c = JsonSerializer.Deserialize<TokenCache>(await File.ReadAllTextAsync(_cfg.TokenCachePath, ct));
                    if (c != null && c.Date == today && !string.IsNullOrEmpty(c.Token))
                    {
                        _cfg.AccessToken = c.Token;
                        _cfg.UserId = c.Uid;
                        UsedCachedToken = true;
                        Console.WriteLine("[Shoonya] Using the token saved earlier today.");
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    // Unreadable cache: fall through to a fresh login.
                }
            }

            if (string.IsNullOrWhiteSpace(_cfg.ClientId) || string.IsNullOrWhiteSpace(_cfg.SecretCode))
            {
                Console.Error.WriteLine("[Shoonya] ClientId / SecretCode missing (env SHOONYA_CLIENT_ID, SHOONYA_SECRET).");
                return false;
            }

            // Step 1 + 2: send the user to Shoonya's hosted login page and capture the authorization code
            string authUrl = $"{AuthorizeUrl}?client_id={Uri.EscapeDataString(_cfg.ClientId)}";
            string? code = await CaptureCodeAsync(authUrl, ct);
            if (string.IsNullOrWhiteSpace(code))
            {
                Console.Error.WriteLine("[Shoonya] No authorization code received.");
                return false;
            }

            // Step 3: exchange it (the code is short-lived and single-use)
            string checksum = Sha256Hex(_cfg.ClientId + _cfg.SecretCode + code);
            string jData = JsonSerializer.Serialize(new { code, checksum });

            string body;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{_cfg.BaseUrl}/GenAcsTok")
                {
                    Content = new StringContent("jData=" + jData, Encoding.UTF8, "text/plain")
                };
                using HttpResponseMessage resp = await _http.SendAsync(req, ct);
                body = await resp.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Console.Error.WriteLine($"[Shoonya] Could not reach the login service: {ex.Message}");
                return false;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                Console.Error.WriteLine($"[Shoonya] Unexpected login reply: {Preview(body)}");
                return false;
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;

                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("stat", out JsonElement st) && st.GetString() == "Ok")
                {
                    string token = FirstString(root, "susertoken", "access_token", "accessToken");
                    if (token.Length == 0)
                    {
                        Console.Error.WriteLine($"[Shoonya] Login said Ok but no token field was found. Fields: {string.Join(", ", root.EnumerateObject().Select(p => p.Name))}");
                        return false;
                    }

                    _cfg.AccessToken = token;
                    _cfg.UserId = FirstString(root, "uid", "actid");

                    try
                    {
                        await File.WriteAllTextAsync(_cfg.TokenCachePath,
                            JsonSerializer.Serialize(new TokenCache { Token = token, Uid = _cfg.UserId, Date = today }), ct);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"[Shoonya] Could not save the token for later runs: {ex.Message}");
                    }

                    Console.WriteLine($"[Shoonya] Login OK, uid={_cfg.UserId}");
                    return true;
                }

                string emsg = root.ValueKind == JsonValueKind.Object ? FirstString(root, "emsg") : "";
                Console.Error.WriteLine($"[Shoonya] Login failed: {(emsg.Length > 0 ? emsg : Preview(body))}");
                return false;
            }
        }

        private async Task<string?> CaptureCodeAsync(string authUrl, CancellationToken ct)
        {
            Console.WriteLine();
            Console.WriteLine("Shoonya - sign in in your browser (User ID, password and TOTP):");
            Console.WriteLine(authUrl);

            // Automatic capture when the registered redirect URL is localhost
            HttpListener? listener = null;
            if (Uri.TryCreate(_cfg.RedirectUrl, UriKind.Absolute, out Uri? redirect) && redirect.IsLoopback)
            {
                string prefix = $"{redirect.Scheme}://{redirect.Host}:{redirect.Port}{redirect.AbsolutePath}";
                if (!prefix.EndsWith('/')) prefix += "/";

                try
                {
                    listener = new HttpListener();
                    listener.Prefixes.Add(prefix);
                    listener.Start();
                }
                catch (HttpListenerException ex)
                {
                    Console.WriteLine($"[Shoonya] Couldn't listen on {prefix} ({ex.Message}). Falling back to manual paste.");
                    try { listener?.Close(); } catch (ObjectDisposedException) { }
                    listener = null;
                }
            }
            else
            {
                Console.WriteLine("[Shoonya] Automatic capture is off: RedirectUrl is not a localhost address.");
            }

            ConsoleHelpers.TryOpenBrowser(authUrl);

            string? code = null;
            if (listener != null)
            {
                Console.WriteLine(
                    $"[Shoonya] Waiting up to {_cfg.LoginTimeoutSeconds}s for the redirect to {_cfg.RedirectUrl} " +
                    "(press Enter to paste the code manually instead)...");

                ConsoleHelpers.EnterPressed(); // drop any stray key presses typed earlier
                try
                {
                    code = await WaitForCodeAsync(listener, ct);
                }
                finally
                {
                    try { listener.Close(); } catch (ObjectDisposedException) { }
                }
            }

            if (string.IsNullOrEmpty(code))
            {
                // Manual fallback: paste the full redirected URL (or just the code)
                Console.WriteLine("[Shoonya] After login, paste the full redirected URL (or only the code) and press Enter:");
                Console.Write("> ");
                string? pasted = Console.ReadLine()?.Trim();
                if (string.IsNullOrEmpty(pasted)) return null;

                Match m = Regex.Match(pasted, @"[?&]code=([^&\s]+)");
                code = m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : pasted;
            }

            return code;
        }

        /// <summary>Answers requests on the redirect URL until one carries ?code=... (a stray favicon request is ignored).</summary>
        private async Task<string?> WaitForCodeAsync(HttpListener listener, CancellationToken ct)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(_cfg.LoginTimeoutSeconds);
            Task<HttpListenerContext>? pending = null;

            try
            {
                while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    pending ??= listener.GetContextAsync();
                    await Task.WhenAny(pending, Task.Delay(200));

                    if (ConsoleHelpers.EnterPressed())
                    {
                        return null; // user wants to paste instead
                    }

                    if (!pending.IsCompleted) continue;

                    HttpListenerContext ctx = await pending;
                    pending = null;

                    string? code = ctx.Request.QueryString["code"];
                    byte[] html = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(code)
                        ? "<html><body>Waiting for the Shoonya login...</body></html>"
                        : "<html><body>Shoonya login complete. You can close this tab.</body></html>");
                    ctx.Response.ContentType = "text/html";
                    ctx.Response.OutputStream.Write(html, 0, html.Length);
                    ctx.Response.Close();

                    if (!string.IsNullOrEmpty(code)) return code;
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                Console.WriteLine("[Shoonya] Local callback listener stopped; falling back to manual paste.");
            }
            finally
            {
                // The listener is closed right after this, which fails a request still waiting; that is expected.
                if (pending is not null)
                {
                    _ = pending.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                Console.WriteLine("[Shoonya] Timed out waiting for the redirect.");
            }

            return null;
        }

        private static string FirstString(JsonElement obj, params string[] names)
        {
            foreach (string name in names)
            {
                if (obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                {
                    string text = value.GetString() ?? "";
                    if (text.Length > 0) return text;
                }
            }

            return "";
        }

        private static string Preview(string text) => text.Length <= 200 ? text : text[..200] + "...";

        // SHA256(client_id + secret_key + auth_code), lowercase hex
        private static string Sha256Hex(string s)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(s));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }

    // ======================================================================
    // REST client
    // ======================================================================
    public class ShoonyaClient
    {
        private readonly HttpClient _http;
        private readonly ShoonyaConfig _cfg;
        private readonly SemaphoreSlim _rate = new(1, 1);
        private readonly ConcurrentQueue<DateTime> _stamps = new();
        private readonly ConcurrentDictionary<string, List<OptionQuote>> _chainCache = new();

        public ShoonyaClient(ShoonyaConfig cfg, HttpClient? http = null)
        {
            _cfg = cfg;
            _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        }

        /// <summary>POSTs jData (and, if configured, jKey) with the Bearer header; returns the parsed JSON reply.</summary>
        private async Task<JsonElement> PostAsync(string endpoint, object payload, CancellationToken ct)
        {
            string form = "jData=" + JsonSerializer.Serialize(payload);
            if (_cfg.SendJKeyInBody) form += "&jKey=" + Uri.EscapeDataString(_cfg.AccessToken);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_cfg.BaseUrl}/{endpoint}")
            {
                Content = new StringContent(form, Encoding.UTF8, "text/plain")
            };
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_cfg.AccessToken}");

            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                string preview = body.Length <= 200 ? body : body[..200] + "...";
                throw new InvalidOperationException($"Shoonya sent a reply that is not JSON (HTTP {(int)resp.StatusCode}): {preview}");
            }
        }

        private async Task ThrottleAsync(CancellationToken ct)
        {
            await _rate.WaitAsync(ct);
            try
            {
                while (true)
                {
                    DateTime now = DateTime.UtcNow;
                    while (_stamps.TryPeek(out DateTime t) && (now - t).TotalSeconds >= 1) _stamps.TryDequeue(out _);
                    if (_stamps.Count < _cfg.MaxOrdersPerSecond) { _stamps.Enqueue(now); return; }
                    await Task.Delay(50, ct);
                }
            }
            finally { _rate.Release(); }
        }

        // ------------------------------------------------------------------
        // Session check (Limits is a cheap authenticated call). The saved-today token can still be dead, for example
        // after a second login elsewhere. If the reply says the session is bad, the other auth style (header only /
        // header + jKey) is tried once; the one that works is kept in cfg.SendJKeyInBody.
        // ------------------------------------------------------------------
        public async Task<(SessionCheck State, string Detail)> ValidateSessionAsync(CancellationToken ct = default)
        {
            bool original = _cfg.SendJKeyInBody;
            string detail = "";

            foreach (bool withKey in new[] { original, !original })
            {
                _cfg.SendJKeyInBody = withKey;

                try
                {
                    JsonElement root = await PostAsync("Limits", new { uid = _cfg.UserId, actid = _cfg.UserId }, ct);

                    if (Str(root, "stat") == "Ok")
                    {
                        return (SessionCheck.Valid, "");   // keeps the style that worked
                    }

                    detail = Str(root, "emsg");
                    if (!IsSessionError(detail))
                    {
                        _cfg.SendJKeyInBody = original;
                        return (SessionCheck.Unknown, detail.Length > 0 ? detail : "unexpected reply");
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    _cfg.SendJKeyInBody = original;
                    return (SessionCheck.Unknown, ex.Message);
                }
            }

            _cfg.SendJKeyInBody = original;
            return (SessionCheck.Expired, detail);
        }

        private static bool IsSessionError(string emsg) =>
            emsg.Contains("Session Expired", StringComparison.OrdinalIgnoreCase) ||
            emsg.Contains("Invalid Session", StringComparison.OrdinalIgnoreCase);

        // ------------------------------------------------------------------
        // Option chain: GetOptionChain { uid, exch, tsym, strprc, cnt }.
        //   tsym  = the symbol of ANY option or future of the underlying (not the bare underlying name),
        //   strprc= mid price of the chain, cnt = strikes returned on each side of it.
        // Rows carry tsym, token, optt, strprc, ls (lot size), ti (tick size). Cached per day because strikes and
        // tokens don't change intraday. Pass refresh = true to force a new call.
        // ------------------------------------------------------------------
        public async Task<List<OptionQuote>> GetOptionChainAsync(
            string exch, string seedTsym, decimal centerStrike, int? count = null,
            bool refresh = false, CancellationToken ct = default)
        {
            int cnt = count ?? _cfg.ChainStrikeCount;
            string key = $"{exch}|{seedTsym}|{centerStrike}|{cnt}|{DateTime.Now:yyyyMMdd}";
            if (!refresh && _chainCache.TryGetValue(key, out List<OptionQuote>? cached)) return cached;

            var list = new List<OptionQuote>();
            JsonElement root;
            try
            {
                root = await PostAsync("GetOptionChain", new
                {
                    uid = _cfg.UserId,
                    exch,
                    tsym = seedTsym,
                    strprc = centerStrike.ToString(CultureInfo.InvariantCulture),
                    cnt = cnt.ToString(CultureInfo.InvariantCulture)
                }, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                Console.Error.WriteLine($"[Shoonya] GetOptionChain failed: {ex.Message}");
                return list;
            }

            if (root.ValueKind == JsonValueKind.Object && Str(root, "stat") == "Ok" &&
                root.TryGetProperty("values", out JsonElement vals) && vals.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement v in vals.EnumerateArray())
                {
                    string tsym = Str(v, "tsym");
                    list.Add(new OptionQuote
                    {
                        Tsym = tsym,
                        Strike = Dec(Str(v, "strprc")),
                        Type = Str(v, "optt"),
                        Token = Str(v, "token"),
                        LotSize = int.TryParse(Str(v, "ls"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ls) ? ls : 0,
                        TickSize = Dec(Str(v, "ti")),
                        Ltp = Dec(Str(v, "lp")),
                        Oi = long.TryParse(Str(v, "oi"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long oi) ? oi : 0,
                        Expiry = ParseExpiry(tsym)
                    });
                }
            }
            else
            {
                string msg = root.ValueKind == JsonValueKind.Object ? Str(root, "emsg") : "";
                Console.Error.WriteLine($"[Shoonya] GetOptionChain failed: {(msg.Length > 0 ? msg : "unexpected reply")}");
                return list;   // not cached on failure
            }

            _chainCache[key] = list;
            return list;
        }

        /// <summary>
        /// Confirms one contract with Shoonya. <paramref name="seedTsym"/> is the symbol built by
        /// <see cref="ShoonyaSymbols.Build"/>; it is used to ask for the chain and then matched against the rows.
        /// Returns null if Shoonya does not list it.
        /// </summary>
        public async Task<OptionQuote?> ResolveOptionAsync(
            string exch, string seedTsym, decimal strike, string optType, CancellationToken ct = default)
        {
            List<OptionQuote> chain = await GetOptionChainAsync(exch, seedTsym, strike, count: 3, ct: ct);

            OptionQuote? exact = chain.FirstOrDefault(c => c.Tsym.Equals(seedTsym, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            DateTime? wanted = ParseExpiry(seedTsym);
            return chain.FirstOrDefault(c =>
                c.Strike == strike &&
                c.Type.Equals(optType, StringComparison.OrdinalIgnoreCase) &&
                wanted.HasValue && c.Expiry == wanted);
        }

        // ------------------------------------------------------------------
        // Place order
        // ------------------------------------------------------------------
        public async Task<MirrorResult> PlaceOrderAsync(
            string exch, string tsym, int qty, Side side, ProductKind product,
            bool stopLoss, decimal price, decimal? trigger, string remarks, CancellationToken ct)
        {
            await ThrottleAsync(ct);

            var payload = new Dictionary<string, object?>
            {
                ["uid"] = _cfg.UserId,
                ["actid"] = _cfg.UserId,
                ["exch"] = exch,
                ["tsym"] = tsym,
                ["qty"] = qty.ToString(CultureInfo.InvariantCulture),
                ["dscqty"] = "0",
                ["prc"] = price.ToString("0.00", CultureInfo.InvariantCulture),
                ["prd"] = ProductCode(product),
                ["trantype"] = side == Side.Buy ? "B" : "S",
                ["prctyp"] = stopLoss ? "SL-LMT" : "LMT",
                ["ret"] = "DAY",
                ["ordersource"] = "API",
                ["remarks"] = remarks,
            };
            if (stopLoss && trigger.HasValue) payload["trgprc"] = trigger.Value.ToString("0.00", CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(_cfg.AlgoId)) payload["algo_id"] = _cfg.AlgoId;

            try
            {
                JsonElement root = await PostAsync("PlaceOrder", payload, ct);

                if (Str(root, "stat") == "Ok")
                {
                    string orderNo = Str(root, "norenordno");
                    return new MirrorResult { Broker = "Shoonya", Success = true, OrderId = orderNo.Length > 0 ? orderNo : null };
                }

                string emsg = Str(root, "emsg");
                return new MirrorResult { Broker = "Shoonya", Success = false, Error = emsg.Length > 0 ? emsg : "unknown error" };
            }
            catch (TaskCanceledException)
            {
                // Order may or may not have reached the exchange: reconcile in the Order Book (match remarks) before resending.
                return new MirrorResult { Broker = "Shoonya", Success = false, Error = $"timeout - check the Shoonya Order Book before retrying (remarks={remarks})" };
            }
            catch (Exception ex)
            {
                return new MirrorResult { Broker = "Shoonya", Success = false, Error = ex.Message };
            }
        }

        /// <summary>CancelOrder { uid, norenordno }. A failure is normal when the order has already completed.</summary>
        public async Task<MirrorResult> CancelOrderAsync(string orderNo, CancellationToken ct = default)
        {
            try
            {
                JsonElement root = await PostAsync("CancelOrder", new { uid = _cfg.UserId, norenordno = orderNo }, ct);

                if (Str(root, "stat") == "Ok")
                {
                    return new MirrorResult { Broker = "Shoonya", Success = true, OrderId = orderNo };
                }

                string emsg = Str(root, "emsg");
                return new MirrorResult { Broker = "Shoonya", Success = false, Error = emsg.Length > 0 ? emsg : "unknown error" };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return new MirrorResult { Broker = "Shoonya", Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Net quantity held in one contract (PositionBook { uid, actid }), summed over rows that match the symbol, exchange
        /// and product. Returns 0 when Shoonya says there are no positions, and null when the answer could not be read.
        /// </summary>
        public async Task<int?> GetNetQuantityAsync(
            string exch, string tsym, ProductKind product, CancellationToken ct = default)
        {
            JsonElement root;
            try
            {
                root = await PostAsync("PositionBook", new { uid = _cfg.UserId, actid = _cfg.UserId }, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                Console.Error.WriteLine($"[Shoonya] PositionBook failed: {ex.Message}");
                return null;
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                int net = 0;
                foreach (JsonElement p in root.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    if (!Str(p, "tsym").Equals(tsym, StringComparison.OrdinalIgnoreCase)) continue;

                    string rowExch = Str(p, "exch");
                    if (rowExch.Length > 0 && !rowExch.Equals(exch, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!ProductMatches(p, product)) continue;

                    if (int.TryParse(Str(p, "netqty"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int qty)) net += qty;
                }

                return net;
            }

            string emsg = root.ValueKind == JsonValueKind.Object ? Str(root, "emsg") : "";
            if (emsg.Contains("no data", StringComparison.OrdinalIgnoreCase)) return 0;

            Console.Error.WriteLine($"[Shoonya] PositionBook failed: {(emsg.Length > 0 ? emsg : "unexpected reply")}");
            return null;
        }

        // ---- helpers ----
        private static string ProductCode(ProductKind p) => p switch
        {
            ProductKind.Intraday => "I",
            ProductKind.Delivery => "C",
            _ => "M"
        };

        private static string ProductAlias(ProductKind p) => p switch
        {
            ProductKind.Intraday => "MIS",
            ProductKind.Delivery => "CNC",
            _ => "NRML"
        };

        /// <summary>The position book may give the product as a code (M) or a name (NRML); accept either.</summary>
        private static bool ProductMatches(JsonElement row, ProductKind product)
        {
            string prd = Str(row, "prd");
            string alias = Str(row, "s_prdt_ali");
            if (prd.Length == 0 && alias.Length == 0) return true;

            string code = ProductCode(product);
            string name = ProductAlias(product);
            return prd.Equals(code, StringComparison.OrdinalIgnoreCase) ||
                   prd.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                   alias.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                   alias.Equals(code, StringComparison.OrdinalIgnoreCase);
        }

        private static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement p)
                ? (p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString())
                : "";

        private static decimal Dec(string s) =>
            decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal d) ? d : 0m;

        // Handles both symbol styles:
        //   NIFTY09DEC26C24500  (ddMMMyy + C/P + strike)
        //   NIFTY24DEC24000CE   (yyMMM + strike + CE/PE; day unknown -> month end)
        private static DateTime? ParseExpiry(string tsym)
        {
            Match m1 = Regex.Match(tsym, @"^[A-Z&\-]+(\d{2})([A-Z]{3})(\d{2})[CP]\d+$");
            if (m1.Success &&
                DateTime.TryParseExact($"{m1.Groups[1].Value}{m1.Groups[2].Value}{m1.Groups[3].Value}", "ddMMMyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d1))
                return d1;

            Match m2 = Regex.Match(tsym, @"^[A-Z&\-]+(\d{2})([A-Z]{3})\d+(CE|PE)$");
            if (m2.Success &&
                DateTime.TryParseExact($"01{m2.Groups[2].Value}{m2.Groups[1].Value}", "ddMMMyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d2))
                return new DateTime(d2.Year, d2.Month, DateTime.DaysInMonth(d2.Year, d2.Month));

            return null;
        }
    }

    // ======================================================================
    // Shoonya order sender
    // ======================================================================
    public class ShoonyaMirror : IMirrorBroker
    {
        private readonly ShoonyaClient _client;
        private readonly ShoonyaConfig _cfg;
        public string Name => "Shoonya";

        public ShoonyaMirror(ShoonyaConfig cfg, ShoonyaClient client) { _cfg = cfg; _client = client; }

        public async Task<MirrorResult> PlaceAsync(MirrorOrder o, CancellationToken ct = default)
        {
            if (!_cfg.Enabled) return Fail("disabled in config");
            if (string.IsNullOrEmpty(_cfg.AccessToken)) return Fail("not logged in (call ShoonyaAuth.EnsureLoggedInAsync first)");
            if (_cfg.MaxQtyPerOrder.HasValue && o.Quantity > _cfg.MaxQtyPerOrder.Value)
                return Fail($"qty {o.Quantity} exceeds guard {_cfg.MaxQtyPerOrder}");

            // 1) the contract: given directly, or built from underlying / expiry / strike / type and confirmed in the chain
            string? tsym = o.ShoonyaSymbol;
            decimal? chainLtp = null;
            if (string.IsNullOrEmpty(tsym))
            {
                if (!o.Expiry.HasValue) return Fail("need ShoonyaSymbol, or Underlying + Strike + OptionType + Expiry, to find the contract");

                string seed = ShoonyaSymbols.Build(o.Underlying, o.Expiry.Value, o.OptionType, o.Strike);
                OptionQuote? opt = await _client.ResolveOptionAsync(o.Exchange, seed, o.Strike, o.OptionType, ct);
                if (opt == null) return Fail($"no option chain match for {seed}");

                tsym = opt.Tsym;
                chainLtp = opt.Ltp > 0 ? opt.Ltp : null;
            }

            // 2) price (Shoonya has no MKT orders for these contracts, so MARKET becomes a limit through the market)
            bool sl = o.Kind == OrderKind.StopLossLimit;
            decimal price;
            if (o.Kind == OrderKind.Market)
            {
                decimal? reference = o.Ltp ?? chainLtp;
                if (!reference.HasValue) return Fail("no LTP available to convert MARKET -> LMT");
                decimal buf = reference.Value * (_cfg.MarketBufferPct / 100m);
                price = o.Side == Side.Buy ? reference.Value + buf : reference.Value - buf;
            }
            else
            {
                if (!o.Price.HasValue) return Fail("price required for LMT / SL-LMT");
                price = o.Price.Value;
            }
            price = RoundToTick(price, _cfg.TickSize);
            if (price <= 0) return Fail("computed price <= 0");
            decimal? trigger = o.TriggerPrice.HasValue ? RoundToTick(o.TriggerPrice.Value, _cfg.TickSize) : null;

            // 3) send
            string tag = string.IsNullOrEmpty(o.Tag) ? Guid.NewGuid().ToString("N")[..12] : o.Tag;
            return await _client.PlaceOrderAsync(o.Exchange, tsym!, o.Quantity, o.Side, o.Product, sl, price, trigger, tag, ct);
        }

        private MirrorResult Fail(string why) => new() { Broker = Name, Success = false, Error = why };

        private static decimal RoundToTick(decimal p, decimal tick) =>
            Math.Round(p / tick, MidpointRounding.AwayFromZero) * tick;
    }
}