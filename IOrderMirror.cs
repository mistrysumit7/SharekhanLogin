namespace SharekhanLogin;

/// <summary>
/// A second account that repeats every order of the strategy (Zerodha, Shoonya). Each mirror finds the matching
/// contract at its own broker and places the order there. Mirrors never throw: a problem is printed instead.
/// </summary>
internal interface IOrderMirror
{
    string Name { get; }

    /// <summary>One line for the start-up banner.</summary>
    string Describe();

    /// <summary>
    /// Called once the strategy has picked its contracts and before any order is due, so a mirror can look up its own
    /// contract details ahead of time instead of while an order waits. Best effort; never throws.
    /// </summary>
    Task PrepareAsync(IReadOnlyList<OptionContract> contracts);

    /// <summary>
    /// Repeats one buy or sell at <paramref name="limitPrice"/>. Returns true when the order was sent (or would have
    /// been, in a dry run) or when there was nothing to do; false when it was not placed.
    /// </summary>
    Task<bool> MirrorAsync(bool buy, OptionContract contract, decimal limitPrice);
}