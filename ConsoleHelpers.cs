using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SharekhanLogin;

internal static class ConsoleHelpers
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        // Don't turn '+' into +: people copy tokens out of this output.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Shows the first few characters only, so keys don't end up in screenshots or logs.</summary>
    public static string Mask(string value)
    {
        if (value.Length <= 4)
        {
            return new string('*', value.Length);
        }

        return value[..4] + new string('*', Math.Min(value.Length - 4, 8));
    }

    public static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            Console.WriteLine("(Couldn't open a browser automatically. Open the URL above yourself.)");
        }
    }

    /// <summary>
    /// True if Enter was pressed since the last call. Never blocks. Returns false when input is redirected
    /// (no interactive console), so the caller simply keeps waiting.
    /// </summary>
    public static bool EnterPressed()
    {
        try
        {
            while (Console.KeyAvailable)
            {
                if (Console.ReadKey(intercept: true).Key == ConsoleKey.Enter)
                {
                    return true;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Input is redirected; there is no keyboard to poll.
        }

        return false;
    }

    /// <summary>Indents the body if it is JSON, otherwise returns it unchanged.</summary>
    public static string PrettyJson(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return JsonSerializer.Serialize(document.RootElement, PrettyOptions);
        }
        catch (JsonException)
        {
            return body;
        }
    }

    /// <summary>Number of items if the body is a JSON array, or an object whose "data" is an array; otherwise null.</summary>
    public static int? CountRecords(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                return root.GetArrayLength();
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.Array)
            {
                return data.GetArrayLength();
            }
        }
        catch (JsonException)
        {
            // Not JSON; nothing to count.
        }

        return null;
    }
}
