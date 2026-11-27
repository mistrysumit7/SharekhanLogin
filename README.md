# Sharekhan API: login, positions and live NSE prices (C# console)

1. Logs in to the Sharekhan Trading API with your static **API key** and **Secure Key**, capturing the request token
   from the browser redirect automatically.
2. Pulls the account's current positions.
3. Streams **live prices for any NSE stock** you choose over Sharekhan's WebSocket.

The login flow follows Sharekhan's official sample
([Sharekhan-API/shareconnectcsharp](https://github.com/Sharekhan-API/shareconnectcsharp)), rewritten for modern .NET.

## One-time setup: the redirect URL

The token is captured by a small web server this app starts on your machine. For that to work, the **redirect URL of
your Sharekhan API app must match the `RedirectUri` setting** (default `http://localhost:5000/callback`). Update the
redirect URL on your app in Sharekhan's Trading API portal, or change `RedirectUri` to whatever you registered, as
long as it is `http://localhost:<port>/...` or `http://127.0.0.1:<port>/...`.

If the redirect goes somewhere else (or the listener can't start), nothing is lost: press Enter while the app is
waiting, or wait for the timeout, and paste the redirected URL or the token instead.

## Run it

1. Install the .NET 8 SDK or newer.
2. Put your keys and customer ID in `appsettings.json` (or use the environment variables below).
3. From this folder: `dotnet run`

A browser window opens for the Sharekhan sign-in. When you finish, the console picks up the token by itself, prints
your positions, and then asks which stocks to stream:

```
Stocks (press Enter to skip): RELIANCE, TCS, 2885
```

Press **Enter** (or Ctrl+C) to stop streaming.

You can skip the browser step by passing a token (quote it, the URL contains `&`):
`dotnet run -- "<redirected URL or request token>"`

## Streaming any NSE stock

Type any mix of these, comma separated:

| You type | What happens |
|---|---|
| `RELIANCE` | Looked up in Sharekhan's NSE scrip master (`GET /master/NC`) and turned into its scrip code. If several instruments match (e.g. different series), the plain `EQ` one is used, otherwise you pick from a numbered list. A partial name such as `REL` lists the closest matches. |
| `2885` | Used as the NSE scrip code directly; no master download. |
| `NC2885` | Used as the socket key directly; no master download. |

Set `StreamSymbols` in `appsettings.json` (or `SHAREKHAN_STREAM_SYMBOLS`) to skip the prompt.

The socket key is the exchange code plus the scrip code (`NC` = NSE cash), which is the format in Sharekhan's SDK
samples (`NC22`, `NF37833`, ...). `StreamFeed` chooses what is sent: `ltp` (last traded price, default) or `depth`
(market depth).

Each message is printed with a timestamp. The tick layout isn't documented in any Sharekhan SDK, so the **raw message
is always shown**; if it contains a field named like `ltp` / `lastTradedPrice`, the price is shown in front of it.

**Market hours:** NSE trades Monday to Friday, 09:15-15:30 IST. Outside those hours the connection can succeed but
send nothing; the app says so after 20 seconds.

**Reliability:** a heartbeat is sent every `HeartbeatSeconds` (default 30), and if the connection drops it reconnects
and re-subscribes (up to 5 failed attempts in a row, then it stops and tells you). The access token expires, so a
long-running session may need a fresh login.

## Settings

| `appsettings.json` key | Environment variable | Notes |
|---|---|---|
| `ApiKey` | `SHAREKHAN_API_KEY` | Your API key |
| `SecretKey` | `SHAREKHAN_SECRET_KEY` | Your **Secure Key** (32 characters) |
| `CustomerId` | `SHAREKHAN_CUSTOMER_ID` | Needed for positions. Asked at start-up if not set |
| `VendorKey` | `SHAREKHAN_VENDOR_KEY` | Vendor logins only; leave `null` for a customer login |
| `VersionId` | `SHAREKHAN_VERSION_ID` | `1005`, `1006`, or `null` (see below) |
| `State` | `SHAREKHAN_STATE` | Sent with the login; the sample uses `12345` |
| `RedirectUri` | `SHAREKHAN_REDIRECT_URI` | Must match your Sharekhan app's redirect URL (localhost only) |
| `CallbackTimeoutSeconds` | – | How long to wait for the browser redirect (default 300) |
| `RequestToken` | `SHAREKHAN_REQUEST_TOKEN` | Optional. Skips the browser step if set |
| `OpenBrowser` | – | Open the login URL automatically |
| `PrintAccessToken` | – | Print the full access token (masked by default) |
| `StreamSymbols` | `SHAREKHAN_STREAM_SYMBOLS` | Stocks to stream; `null` = ask after login |
| `StreamFeed` | – | `ltp` (default) or `depth` |
| `HeartbeatMessage` | – | Text sent to keep the socket alive (default `ping`, as in Sharekhan's Python SDK). `""` turns it off |
| `HeartbeatSeconds` | – | Seconds between heartbeats (default 30) |

Environment variables override the file. If this code goes into a shared repo, use them instead of writing real
keys into `appsettings.json`.

## How the login works

1. A local listener starts on the `RedirectUri` port, then the browser opens
   `https://api.sharekhan.com/skapi/auth/login.html?api_key=…&state=…&version_id=…`.
2. You sign in. Sharekhan redirects to your registered redirect URL with an encrypted request token, and the
   listener reads it from the query string (any parameter named like `request_token`).
3. The app decrypts the token with your Secure Key (AES-GCM, 16-byte zero nonce), swaps the two halves around the
   `|`, re-encrypts it, and POSTs it to `https://api.sharekhan.com/skapi/services/access/token`.
4. The access token is read from `data.token` in the response (the path Sharekhan's Node SDK uses; the first string
   property named `token` is accepted if the layout differs).
5. `GET https://api.sharekhan.com/skapi/services/trades/{customerId}` is called with the headers `api-key`,
   `access-token` (and `vendor-key` for vendor logins), and the response is printed.
6. The stream connects to `wss://stream.sharekhan.com/skstream/api/stream?ACCESS_TOKEN=…&API_KEY=…`, sends
   `{"action":"subscribe","key":["feed"],"value":[""]}` and then
   `{"action":"feed","key":["ltp"],"value":["NC2885,NC11536"]}`.

**versionId:** with `1005`/`1006` the token is encoded as URL-safe Base64; with `null` it is plain Base64 (this mirrors
`GenerateAccessToken` vs `GenerateAccessTokenWithoutVersionId` in the sample). The login URL and request body include
`version_id` / `versionId` only when it is set.

## About "positions"

The positions call is `/trades/{customerId}`. That is what Sharekhan's C# sample exposes as `positions(customerId)`;
the Python and Node SDKs call the same endpoint `trades`, and the API documentation describes it as the day's
executed trades. Long-term stock holdings are a separate endpoint (`/holdings/{customerId}`), which is not called here.

## Notes

- Request tokens are single use. If the exchange fails, sign in again.
- BouncyCastle is required for the login because .NET's built-in `AesGcm` doesn't accept 16-byte nonces. The
  WebSocket uses the framework's own `ClientWebSocket`, so it adds no package.
- The access token grants access to your trading account. It is masked in the console unless `PrintAccessToken` is on,
  and the stream URL (which contains it) is never printed.
- Third-party guides (e.g. Tradetron's Sharekhan setup notes) say Sharekhan may require your static IP to be
  registered with their support team. If you get an IP-related error, check that first.
- The master-list and tick formats aren't shown in any SDK, so both are parsed tolerantly. If the master lookup says
  it can't find the symbol and code fields, it prints the field names it received; type the scrip code instead
  (e.g. `2885`) to bypass the lookup.
- Not included: the profile (user details) and logout calls from Sharekhan's documentation, and order-update
  (`ack`) streaming. Their details aren't in the sample repos.
