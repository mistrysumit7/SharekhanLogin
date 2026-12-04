namespace SharekhanLogin;

internal enum StrategyState { Watching, Entering, InPosition, Exiting, Done }

internal enum Decision
{
    None,
    Buy,

    /// <summary>Target reached: sell everything.</summary>
    SellTarget,

    /// <summary>Target reached with the trailing stop on: sell only the target lots; the rest keep trailing.</summary>
    SellTargetPart,

    /// <summary>Stop hit: sell everything still held. The fixed StopPrice is always active; with TrailingStop it rises after the target.</summary>
    SellStop
}

/// <summary>
/// The trading rules, with no I/O so they are easy to test:
///   Watching   - buy the first picked option whose price crosses UP through EntryPrice (and is still below TargetPrice).
///   InPosition - sell at or above TargetPrice, or at or below the stop, whichever happens first.
///                The stop is StopPrice and it is ALWAYS active, from the moment of the entry.
///                With TrailingStop and 2+ lots, the target sells only half of the lots; the engine then stays in position and
///                the stop starts trailing for the rest: it becomes highest price seen - trail points (never below StopPrice,
///                never moving down). Before the target the stop is just StopPrice, with or without TrailingStop.
/// Only one position is ever taken; once one option triggers, the other is ignored.
/// </summary>
internal sealed class StrategyEngine
{
    private const int MaxExitAttempts = 3;

    private readonly StrategySettings _settings;
    private readonly Dictionary<string, decimal> _last;
    private int _exitAttempts;
    private decimal _highest;
    private bool _targetBooked;

    /// <param name="startPrices">Scrip code to the price seen during the scan (the starting point for "crossing up").</param>
    public StrategyEngine(StrategySettings settings, IDictionary<string, decimal> startPrices)
    {
        _settings = settings;
        _last = new Dictionary<string, decimal>(startPrices);
    }

    public StrategyState State { get; private set; } = StrategyState.Watching;

    public string? EntryCode { get; private set; }

    /// <summary>Highest price of the entered option since the entry (0 before the entry).</summary>
    public decimal Highest => _highest;

    /// <summary>True once the target lots have been sold and only the trailing lots are left.</summary>
    public bool TargetBooked => _targetBooked;

    /// <summary>True once the trailing stop is on: TrailingStop is enabled and the target lots have been sold.</summary>
    public bool TrailingActive => _settings.TrailingStop && _targetBooked;

    /// <summary>
    /// Where the trailing stop sits (or would sit once it starts): the highest price minus the trail points, never below StopPrice.
    /// Only meaningful with TrailingStop on.
    /// </summary>
    public decimal TrailingStopLevel => Math.Max(_settings.StopPrice, _highest - _settings.EffectiveTrailPoints);

    /// <summary>
    /// The level at or below which the position is sold. Always at least StopPrice: StopPrice itself until the target is
    /// reached (or always, without TrailingStop), then the trailing stop when it is higher.
    /// </summary>
    public decimal CurrentStop => TrailingActive ? TrailingStopLevel : _settings.StopPrice;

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
                    _highest = ltp;
                    return Decision.Buy;
                }

                return Decision.None;

            case StrategyState.InPosition:
                if (code != EntryCode)
                {
                    return Decision.None;
                }

                if (ltp > _highest)
                {
                    _highest = ltp;
                }

                if (!_targetBooked && ltp >= _settings.TargetPrice)
                {
                    State = StrategyState.Exiting;
                    return _settings.TargetLots < _settings.Lots ? Decision.SellTargetPart : Decision.SellTarget;
                }

                if (ltp <= CurrentStop)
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

    /// <summary>The target lots were sold; keep the rest, which now exit only at the stop, trailing from now on.</summary>
    public void TargetPartPlaced()
    {
        _targetBooked = true;
        _exitAttempts = 0;
        State = StrategyState.InPosition;
    }

    /// <summary>The entry order failed; stop without a position.</summary>
    public void Abort() => State = StrategyState.Done;

    public void Finish() => State = StrategyState.Done;

    /// <summary>The exit order failed: try again on the next tick, up to a few times.</summary>
    public void ExitFailed() =>
        State = ++_exitAttempts >= MaxExitAttempts ? StrategyState.Done : StrategyState.InPosition;
}