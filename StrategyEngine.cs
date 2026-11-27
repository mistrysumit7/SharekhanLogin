namespace SharekhanLogin;

internal enum StrategyState { Watching, Entering, InPosition, Exiting, Done }

internal enum Decision { None, Buy, SellTarget, SellStop }

/// <summary>
/// The trading rules, with no I/O so they are easy to test:
///   Watching   - buy the first picked option whose price crosses UP through EntryPrice (and is still below TargetPrice).
///   InPosition - sell at or above TargetPrice, or at or below StopPrice, whichever happens first.
/// Only one position is ever taken; once one option triggers, the other is ignored.
/// </summary>
internal sealed class StrategyEngine
{
    private const int MaxExitAttempts = 3;

    private readonly StrategySettings _settings;
    private readonly Dictionary<string, decimal> _last;
    private int _exitAttempts;

    /// <param name="startPrices">Scrip code to the price seen during the scan (the starting point for "crossing up").</param>
    public StrategyEngine(StrategySettings settings, IDictionary<string, decimal> startPrices)
    {
        _settings = settings;
        _last = new Dictionary<string, decimal>(startPrices);
    }

    public StrategyState State { get; private set; } = StrategyState.Watching;

    public string? EntryCode { get; private set; }

    public Decision OnTick(string code, decimal ltp)
    {
        if (!_last.TryGetValue(code, out decimal previous))
        {
            return Decision.None;
        }

        _last[code] = ltp;

        switch (State)
        {
            case StrategyState.Watching:
                if (previous < _settings.EntryPrice && ltp >= _settings.EntryPrice && ltp < _settings.TargetPrice)
                {
                    State = StrategyState.Entering;
                    return Decision.Buy;
                }

                return Decision.None;

            case StrategyState.InPosition:
                if (code != EntryCode)
                {
                    return Decision.None;
                }

                if (ltp >= _settings.TargetPrice)
                {
                    State = StrategyState.Exiting;
                    return Decision.SellTarget;
                }

                if (ltp <= _settings.StopPrice)
                {
                    State = StrategyState.Exiting;
                    return Decision.SellStop;
                }

                return Decision.None;

            default:
                return Decision.None;
        }
    }

    public void EntryPlaced(string code)
    {
        EntryCode = code;
        State = StrategyState.InPosition;
    }

    /// <summary>The entry order failed; stop without a position.</summary>
    public void Abort() => State = StrategyState.Done;

    public void Finish() => State = StrategyState.Done;

    /// <summary>The exit order failed: try again on the next tick, up to a few times.</summary>
    public void ExitFailed() =>
        State = ++_exitAttempts >= MaxExitAttempts ? StrategyState.Done : StrategyState.InPosition;
}
