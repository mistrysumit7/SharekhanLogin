using System.Globalization;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Saves a downloaded contract list (a scrip master or an instruments list) in a small JSON file, one file per list per
/// day, so the next run on the same day reads the file instead of downloading the list again.
///   * A file is only reused on the day it was saved (the Indian calendar day: new contracts and expiries appear every day).
///     A file from an earlier day is ignored and deleted when the new one is saved.
///   * A file that cannot be read, or is empty, is ignored and the list is downloaded again.
///   * Writing is best effort: if the file cannot be saved, the run carries on with the list it already has.
/// The files live in the "contract_cache" folder (next to the saved login tokens, relative to the working directory). Delete
/// a file, or set StrategySettings.UseContractCache to false, to force a fresh download.
/// </summary>
internal static class ContractCache
{
    public const string Folder = "contract_cache";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private sealed class Envelope<T>
    {
        public string Date { get; set; } = "";
        public string SavedAt { get; set; } = "";
        public int Count { get; set; }
        public List<T> Items { get; set; } = new();
    }

    /// <summary>Today's date in India (IST), as used in the file names.</summary>
    private static string Today => DateTime.UtcNow.AddHours(5.5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Where the list called <paramref name="name"/> is (or would be) saved today.</summary>
    public static string PathFor(string name) => Path.GetFullPath(Path.Combine(Folder, $"{Safe(name)}_{Today}.json"));

    /// <summary>Today's saved list, or null when there is none (missing, from another day, empty or unreadable).</summary>
    public static List<T>? TryLoad<T>(string name)
    {
        string path = PathFor(name);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            Envelope<T>? saved = JsonSerializer.Deserialize<Envelope<T>>(File.ReadAllText(path), Json);
            if (saved is null || saved.Date != Today || saved.Items.Count == 0)
            {
                Console.WriteLine($"Contracts: the saved list {path} is empty or not from today; downloading it again.");
                TryDelete(path);
                return null;
            }

            return saved.Items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Console.WriteLine($"Contracts: the saved list {path} could not be read ({ex.Message}); downloading it again.");
            TryDelete(path);
            return null;
        }
    }

    /// <summary>Saves the list for the rest of today and removes the older days' files of the same list. Never throws.</summary>
    public static void Save<T>(string name, IReadOnlyCollection<T> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            string path = PathFor(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var envelope = new Envelope<T>
            {
                Date = Today,
                SavedAt = DateTime.UtcNow.AddHours(5.5).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " IST",
                Count = items.Count,
                Items = items.ToList()
            };

            // Write to a temporary file first, so a run that reads the list at the same moment never sees half a file.
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(envelope, Json));
            File.Move(temp, path, overwrite: true);

            foreach (string old in Directory.GetFiles(Path.GetDirectoryName(path)!, $"{Safe(name)}_*.json"))
            {
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(old);
                }
            }

            Console.WriteLine($"Contracts: saved {items.Count} to {path}. Later runs today will use it instead of downloading.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"Contracts: could not save the list ({ex.Message}); it will be downloaded again next time.");
        }
    }

    private static string Safe(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not important: the next save replaces it anyway.
        }
    }
}
