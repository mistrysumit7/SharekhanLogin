using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Authenticated calls made with the access token. Requests carry the same headers as Sharekhan's samples:
/// <c>api-key</c>, <c>access-token</c> and (vendor logins only) <c>vendor-key</c>.
/// </summary>
public sealed class SharekhanApiClient
{
    public const string ServicesBaseUrl = "https://api.sharekhan.com/skapi/services";

    private readonly SharekhanOptions _options;
    private readonly HttpClient _http;
    private readonly string _accessToken;

    public SharekhanApiClient(SharekhanOptions options, HttpClient http, string accessToken)
    {
        _options = options;
        _http = http;
        _accessToken = accessToken;
    }

    /// <summary>
    /// GET /trades/{customerId}. This is the call Sharekhan's C# sample exposes as <c>positions(customerId)</c>
    /// (the Python and Node SDKs call the same endpoint "trades"; the API docs describe it as the day's executed trades).
    /// </summary>
    public Task<ApiResult> GetPositionsAsync(string customerId, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"{ServicesBaseUrl}/trades/{Uri.EscapeDataString(customerId)}", null, cancellationToken);

    /// <summary>GET /master/{exchange}: every instrument on an exchange ("NC" is NSE cash, "NF" is NSE F&amp;O).</summary>
    public Task<ApiResult> GetMasterAsync(string exchange, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"{ServicesBaseUrl}/master/{Uri.EscapeDataString(exchange)}", null, cancellationToken);

    /// <summary>POST /orders with a JSON body. Check the field names against Sharekhan's order docs/SDK before going live.</summary>
    public Task<ApiResult> PlaceOrderAsync(object order, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"{ServicesBaseUrl}/orders", order, cancellationToken);

    private async Task<ApiResult> SendAsync(
        HttpMethod method, string url, object? payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("api-key", _options.ApiKey);
        request.Headers.TryAddWithoutValidation("access-token", _accessToken);
        if (!string.IsNullOrWhiteSpace(_options.VendorKey))
        {
            request.Headers.TryAddWithoutValidation("vendor-key", _options.VendorKey);
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        return new ApiResult((int)response.StatusCode, response.IsSuccessStatusCode, body);
    }
}
