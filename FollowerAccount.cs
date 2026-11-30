using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// The second ("follower") account that receives the mirrored trades.
/// ApiKey and AccessToken come from Sumit.json; every other key in that file is optional:
///   CustomerId  - the second account's Sharekhan customer ID (asked for at start-up if missing)
///   DryRun      - true (default): print the orders only. Set to false to really send them.
///   LimitBuffer - rupees added to (buy) / taken off (sell) the live price for a marketable limit order. Default 1.00
///   RmsCode     - defaults to "ANY", as in Sharekhan's samples
/// </summary>
internal sealed class FollowerAccount
{
    public const string DefaultFileName = "Sumit.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string ApiKey { get; private set; } = "";
    public string AccessToken { get; private set; } = "";
    public string CustomerId { get; set; } = "";
    public bool DryRun { get; private set; } = false;
    public decimal LimitBuffer { get; private set; } = 1.00m;
    public string RmsCode { get; private set; } = "ANY";
    public string SourcePath { get; private set; } = "";

    /// <summary>The "exp" claim of the access token (it is a JWT), or null if it can't be read.</summary>
    public DateTimeOffset? TokenExpiry => ReadJwtExpiry(AccessToken);

    public bool IsTokenExpired => TokenExpiry is { } expiry && expiry <= DateTimeOffset.UtcNow;

    /// <summary>Throws InvalidOperationException (or IOException) with a readable message if the file is unusable.</summary>
    public static FollowerAccount Load(string fileName = DefaultFileName)
    {
        string path = Locate(fileName) ?? throw new IOException(
            $"Couldn't find {fileName}. Looked next to the program ({AppContext.BaseDirectory}) and in the " +
            $"working folder ({Directory.GetCurrentDirectory()}), including a LoginDetailList subfolder of each.");

        RawFile? raw;
        try
        {
            raw = JsonSerializer.Deserialize<RawFile>(File.ReadAllText(path), ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON: {ex.Message}", ex);
        }

        if (raw is null || string.IsNullOrWhiteSpace(raw.ApiKey) || string.IsNullOrWhiteSpace(raw.AccessToken))
        {
            throw new InvalidOperationException($"{path} must contain both \"ApiKey\" and \"AccessToken\".");
        }

        var account = new FollowerAccount
        {
            ApiKey = raw.ApiKey.Trim(),
            AccessToken = raw.AccessToken.Trim(),
            CustomerId = ReadText(raw.CustomerId),
            DryRun = raw.DryRun ?? false,
            LimitBuffer = raw.LimitBuffer ?? 1.00m,
            RmsCode = string.IsNullOrWhiteSpace(raw.RmsCode) ? "ANY" : raw.RmsCode.Trim(),
            SourcePath = path
        };

        if (account.LimitBuffer < 0)
        {
            throw new InvalidOperationException($"LimitBuffer in {path} can't be negative.");
        }

        return account;
    }

    private static string? Locate(string fileName)
    {
        foreach (string folder in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            foreach (string candidate in new[]
                     {
                         Path.Combine(folder, fileName),
                         Path.Combine(folder, "LoginDetailList", fileName)
                     })
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>CustomerId may be written as a JSON string or a JSON number.</summary>
    private static string ReadText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()?.Trim() ?? "",
        JsonValueKind.Number => element.GetRawText(),
        _ => ""
    };

    private static DateTimeOffset? ReadJwtExpiry(string token)
    {
        try
        {
            string[] parts = token.Split('.');
            if (parts.Length < 2)
            {
                return null;
            }

            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');

            using JsonDocument document = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (document.RootElement.TryGetProperty("exp", out JsonElement exp) && exp.TryGetInt64(out long seconds))
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            // Not a JWT we can read; the API will tell us if the token is bad.
        }

        return null;
    }

    private sealed class RawFile
    {
        public string? ApiKey { get; set; }
        public string? AccessToken { get; set; }
        public JsonElement CustomerId { get; set; }
        public bool? DryRun { get; set; }
        public decimal? LimitBuffer { get; set; }
        public string? RmsCode { get; set; }
    }
}
