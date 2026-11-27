using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Implements the two login steps from Sharekhan's C# sample:
///   1. BuildLoginUrl()               - the page where the user signs in.
///   2. GenerateAccessTokenAsync(...) - exchanges the request token returned after sign-in for an access token.
/// </summary>
public sealed class SharekhanAuthClient
{
    public const string LoginUrlBase = "https://api.sharekhan.com/skapi/auth/login.html";
    public const string AccessTokenUrl = "https://api.sharekhan.com/skapi/services/access/token";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Keep '+' etc. as-is in the Base64 token instead of writing +.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SharekhanOptions _options;
    private readonly HttpClient _http;

    public SharekhanAuthClient(SharekhanOptions options, HttpClient http)
    {
        _options = options;
        _http = http;
    }

    /// <summary>Builds the browser login URL (api_key, optional vendor_key, state, optional version_id).</summary>
    public string BuildLoginUrl()
    {
        var url = new StringBuilder(LoginUrlBase);
        url.Append("?api_key=").Append(Uri.EscapeDataString(_options.ApiKey));

        if (!string.IsNullOrWhiteSpace(_options.VendorKey))
        {
            url.Append("&vendor_key=").Append(Uri.EscapeDataString(_options.VendorKey));
        }

        url.Append("&state=").Append(_options.State);

        if (_options.VersionId.HasValue)
        {
            url.Append("&version_id=").Append(_options.VersionId.Value);
        }

        return url.ToString();
    }

    /// <summary>
    /// Decrypts the request token with the Secure Key, swaps the two '|' separated halves, re-encrypts it and
    /// POSTs it to /access/token. Does not throw on non-2xx responses; inspect the returned result instead.
    /// </summary>
    public async Task<ApiResult> GenerateAccessTokenAsync(
        string requestToken, CancellationToken cancellationToken = default)
    {
        string decrypted = SharekhanCrypto.Decrypt(requestToken, _options.SecretKey);

        string[] parts = decrypted.Split('|');
        if (parts.Length < 2)
        {
            throw new InvalidOperationException(
                "The decrypted request token is not in the expected 'first|second' format. " +
                "Make sure you used a fresh, unmodified request token.");
        }

        // Same swap as the sample: "first|second" becomes "second|first".
        string swapped = parts[1] + "|" + parts[0];

        // With a versionId the sample uses URL-safe Base64; without one it uses plain Base64.
        bool urlSafe = _options.VersionId.HasValue;
        string encrypted = SharekhanCrypto.Encrypt(swapped, _options.SecretKey, urlSafe);

        var body = new Dictionary<string, object>
        {
            ["apiKey"] = _options.ApiKey,
            ["requestToken"] = encrypted
        };
        if (!string.IsNullOrWhiteSpace(_options.VendorKey))
        {
            body["vendorKey"] = _options.VendorKey;
        }
        body["state"] = _options.State;
        if (_options.VersionId.HasValue)
        {
            body["versionId"] = _options.VersionId.Value;
        }

        string json = JsonSerializer.Serialize(body, JsonOptions);

        using var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, AccessTokenUrl) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        return new ApiResult((int)response.StatusCode, response.IsSuccessStatusCode, responseBody);
    }
}
