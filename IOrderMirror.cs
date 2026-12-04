namespace SharekhanLogin;

/// <summary>Which part of the position a closing order (a sell, or a buy-back when short selling) closes.</summary>
internal enum ExitPart
{
    /// <summary>Everything still open.</summary>
    All,

    /// <summary>
    /// Only the lots that are booked at the target when the trailing stop is on (see <see cref="LotSplit"/>); the
    /// rest stays open and follows the trailing stop.
    /// </summary>
    Target
}

internal static class LotSplit
{
    /// <summary>Lots closed at the target: half of them, rounded up (5 lots: 3 at the target, 2 trail). One lot is not split.</summary>
    public static int TargetLots(int lots) => lots >= 2 ? (lots + 1) / 2 : lots;
}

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
    /// Repeats one order at <paramref name="limitPrice"/>. <paramref name="buy"/> is the side of the order; <paramref name="opening"/>
    /// says whether it opens the position (a buy normally, a sell when short selling) or closes it. Returns true when the
    /// order was sent (or would have been, in a dry run) or when there was nothing to do; false when it was not placed.
    /// <paramref name="part"/> only matters for a closing order: <see cref="ExitPart.Target"/> closes the target lots (half of
    /// this account's lots, rounded up), <see cref="ExitPart.All"/> closes whatever is still open. A closing order only ever
    /// closes what this run opened in the account, so a mirror can never open a position of its own by mistake.
    /// </summary>
    Task<bool> MirrorAsync(bool buy, bool opening, OptionContract contract, decimal limitPrice, ExitPart part = ExitPart.All);
}
