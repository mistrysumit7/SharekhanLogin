using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SharekhanLogin;

/// <summary>
/// Plain-text ledger of what has already been copied into the second account, so a poll only has to compare the
/// main account's positions with this list and send the difference. Open it in Notepad any time:
///
///   # date=2026-11-30 scope=1A2B3C4D
///   NFO|NIFTY 01DEC2026 CE 26100|MIS|50
///
/// Each line is  exchange|trading symbol|product type|net quantity already copied  (negative = short).
/// The quantity is the MAIN account's net quantity that has been handled, not what the second account holds.
///
/// One file per mode (executed_positions.txt for LIVE, executed_positions_dryrun.txt for DRY RUN), so a dry run
/// never makes a later live run believe an order was sent. The header ties the file to one day and one pair of
/// accounts; a file from another day or another account pair is ignored and replaced on the next save.
/// </summary>
internal sealed class ExecutedPositionStore
{
    private readonly string _header;
    private readonly Dictionary<string, decimal> _copied = new(StringComparer.Ordinal);

    public string FilePath { get; }

    /// <summary>True when no usable ledger existed for today and these two accounts.</summary>
    public bool StartedFresh { get; private set; }

    public int Count => _copied.Count;

    public IReadOnlyCollection<string> Keys => _copied.Keys;

    /// <exception cref="FormatException">The file exists for today but a line in it can't be read.</exception>
    public ExecutedPositionStore(string directory, string mainCustomerId, string secondCustomerId, bool dryRun)
    {
        FilePath = Path.Combine(directory, dryRun ? "executed_positions_dryrun.txt" : "executed_positions.txt");
        _header = $"# date={DateTime.Now:yyyy-MM-dd} scope={Scope(mainCustomerId, secondCustomerId)}";
        Load();
    }

    /// <summary>Identity of a position: the same contract in another product type (MIS / NRML) is a separate entry.</summary>
    public static string KeyOf(OpenPosition p) =>
        $"{Clean(p.Exchange)}|{Clean(p.TradingSymbol)}|{Clean(p.ProductType)}".ToUpperInvariant();

    /// <summary>Quantity already copied for this position, 0 when it was never copied.</summary>
    public decimal Get(string key) => _copied.TryGetValue(key, out decimal qty) ? qty : 0m;

    public void Set(string key, decimal qty)
    {
        _copied[key] = qty;
        Save();
    }

    public void Remove(string key)
    {
        if (_copied.Remove(key))
        {
            Save();
        }
    }

    /// <summary>
    /// Writes the file through a temporary copy, so a crash can't leave a half-written ledger behind. A failure to
    /// write is reported but not thrown: the in-memory ledger stays correct for the rest of this run, which is
    /// what stops an order from being sent twice.
    /// </summary>
    public bool Save()
    {
        try
        {
            var lines = new List<string>
            {
                "# Positions already copied to the second account. Last field = main account's net quantity already handled.",
                _header
            };

            foreach (KeyValuePair<string, decimal> entry in _copied.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                lines.Add($"{entry.Key}|{entry.Value.ToString(CultureInfo.InvariantCulture)}");
            }

            string temp = FilePath + ".tmp";
            File.WriteAllLines(temp, lines);
            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(
                $"  WARNING: could not write the ledger {FilePath}: {ex.Message} " +
                "Orders already sent this run are still remembered, but a restart would not know about them.");
            return false;
        }
    }

    private void Load()
    {
        if (!File.Exists(FilePath))
        {
            StartedFresh = true;
            return;
        }

        string[] lines = File.ReadAllLines(FilePath);
        string? header = lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# date=", StringComparison.Ordinal));
        if (header != _header)
        {
            StartedFresh = true; // another day, or another pair of accounts
            return;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            string[] parts = line.Split('|');
            if (parts.Length != 4 ||
                !decimal.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal qty))
            {
                throw new FormatException(
                    $"{FilePath} line {i + 1} is not 'exchange|symbol|product|quantity': \"{line}\". " +
                    "Fix the line, or delete the file to start the day from scratch.");
            }

            _copied[string.Join('|', parts[0], parts[1], parts[2]).ToUpperInvariant()] = qty;
        }
    }

    private static string Clean(string? part) => (part ?? "").Replace('|', '/').Trim();

    /// <summary>Short fingerprint of the two customer IDs, so the file doesn't hold the IDs themselves.</summary>
    private static string Scope(string mainCustomerId, string secondCustomerId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{mainCustomerId}>{secondCustomerId}"));
        return Convert.ToHexString(hash, 0, 4);
    }
}