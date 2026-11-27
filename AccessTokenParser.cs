using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Pulls the access token out of the /access/token response. Sharekhan's Node SDK reads it from
/// <c>data.token</c>; if that path isn't there, any string property named token / accessToken / access_token
/// is accepted (shallowest first), so a small change in the response layout doesn't break the login.
/// </summary>
internal static class AccessTokenParser
{
    public static bool TryExtract(string body, out string token, out string path)
    {
        try
        {
            return TryExtractCore(body, out token, out path);
        }
        catch (JsonException)
        {
            token = "";
            path = "";
            return false;
        }
    }

    private static bool TryExtractCore(string body, out string token, out string path)
    {
        token = "";
        path = "";

        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;

        // Preferred: data.token
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out JsonElement data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("token", out JsonElement preferred) &&
            preferred.ValueKind == JsonValueKind.String)
        {
            string? value = preferred.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                token = value;
                path = "data.token";
                return true;
            }
        }

        // Fallback: breadth-first search so the shallowest match wins.
        var queue = new Queue<(JsonElement Element, string Path)>();
        queue.Enqueue((root, ""));

        while (queue.Count > 0)
        {
            (JsonElement element, string currentPath) = queue.Dequeue();
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                string childPath = currentPath.Length == 0 ? property.Name : currentPath + "." + property.Name;

                if (property.Value.ValueKind == JsonValueKind.String && IsTokenName(property.Name))
                {
                    string? value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        token = value;
                        path = childPath;
                        return true;
                    }
                }
                else if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    queue.Enqueue((property.Value, childPath));
                }
            }
        }

        return false;
    }

    private static bool IsTokenName(string name)
    {
        string normalized = name.Replace("_", "").Replace("-", "");
        return normalized.Equals("token", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("accesstoken", StringComparison.OrdinalIgnoreCase);
    }
}
