namespace SharekhanLogin;

internal enum StrategyState { Watching, Entering, InPosition, Exiting, Done }

/// <summary>
/// What the engine wants done. "Enter" opens the position (a BUY normally, a SELL when short selling) and the exits close
/// it (a SELL normally, a BUY when short selling).
/// </summary>
internal enum Decision
{
    None,

    /// <summary>Open the position.</summary>
    Enter,

    /// <summary>Target reached: close everything.</summary>
    ExitTarget,

    /// <summary>Target reached with the trailing stop on: close only the target lots; the rest keep trailing.</summary>
    ExitTargetPart,

    /// <summary>Stop hit: close everything still open. The fixed stop is always active; with TrailingStop it trails after the target.</summary>
    ExitStop
}

/// <summary>
/// The trading rules, with no I/O so they are easy to test. Normal (buy first) strategy:
///   Watching   - buy the first picked option whose price crosses UP through EntryPrice (and is still below TargetPrice).
///   InPosition - sell at or above TargetPrice, or at or below the stop, whichever happens first.
///                The stop is StopPrice and it is ALWAYS active, from the moment of the entry.
///                With TrailingStop and 2+ lots, the target sells only half of the lots; the engine then stays in position and
///                the stop starts trailing for the rest: a percentage below the highest price seen, which starts at
///                TrailingInitialPercent and grows by TrailingStepPercent for every TrailingIntervalPoints the price has risen
///                above the entry price, up to TrailingMaxPercent (never below StopPrice, never moving down). Before the target
///                the stop is just StopPrice, with or without TrailingStop.
/// With ShortSell on, everything is mirrored with the Short* settings: the entry SELLS (when the price falls down through
/// ShortEntryPrice, or rises up to it with ShortEntryOnRise), the target is BELOW the entry and buys back, the stop is ABOVE it
/// and always active, and the trailing stop (after the target) sits a percentage above the lowest price, never moving up.
/// Only one position is ever taken; once one option triggers, the other is ignored.
/// </summary>
internal sealed class StrategyEngine
{
    private const int MaxExitAttempts = 3;

    private readonly StrategySettings _settings;
    private readonly Dictionary<string, decimal> _last;
    private int _exitAttempts;
    private decimal _best;
    private decimal? _trail; // the trailing stop reached so far; it only ever moves in its protective direction
    private bool _targetBooked;

    /// <param name="startPrices">Scrip code to the price seen during the scan (the starting point for "crossing").</param>
    public StrategyEngine(StrategySettings settings, IDictionary<string, decimal> startPrices)
    {
        _settings = settings;
        _last = new Dictionary<string, decimal>(startPrices);
    }

    public StrategyState State { get; private set; } = StrategyState.Watching;

    public string? EntryCode { get; private set; }

    private bool Short => _settings.ShortSell;

    /// <summary>
    /// The best price of the entered option since the entry (0 before the entry): the highest price, or the lowest when
    /// short selling. The trailing stop follows it.
    /// </summary>
    public decimal BestPrice => _best;

    /// <summary>True once the target lots have been closed and only the trailing lots are left.</summary>
    public bool TargetBooked => _targetBooked;

    /// <summary>True once the trailing stop is on: TrailingStop is enabled and the target lots have been closed.</summary>
    public bool TrailingActive => _settings.TrailingStop && _targetBooked;

    /// <summary>How many TrailingIntervalPoints the best price has moved in the favourable direction beyond the entry price.</summary>
    public int TrailingSteps => StepsFor(_best);

    /// <summary>
    /// The trailing percentage now: TrailingInitialPercent plus TrailingStepPercent for each step, never above TrailingMaxPercent.
    /// </summary>
    public decimal TrailingPercent => PercentFor(_best);

    /// <summary>
    /// Where the trailing stop sits (or would sit once it starts). Normally the highest price less the trailing percentage;
    /// when short selling the lowest price plus the trailing percentage. It never moves back (the percentage grows in steps,
    /// so the plain calculation can dip when it steps up; the stop then stays where it was) and never goes past the fixed
    /// stop (below StopPrice, or above ShortStopPrice). Only meaningful with TrailingStop on.
    /// </summary>
    public decimal TrailingStopLevel
    {
        get
        {
            decimal level = _trail ?? RawTrail(_best);
            return Short ? Math.Min(_settings.StopLevel, level) : Math.Max(_settings.StopLevel, level);
        }
    }

    private int StepsFor(decimal best)
    {
        if (best <= 0)
        {
            return 0; // no price recorded yet (before the entry)
        }

        decimal move = Short ? _settings.EntryLevel - best : best - _settings.EntryLevel;
        return move > 0 ? (int)Math.Floor(move / _settings.TrailingIntervalPoints) : 0;
    }

    private decimal PercentFor(decimal best) =>
        Math.Min(_settings.TrailingInitialPercent + StepsFor(best) * _settings.TrailingStepPercent, _settings.TrailingMaxPercent);

    /// <summary>The stop for a best price by the plain formula, to 2 decimals: best x (1 - percent), or best x (1 + percent) when short.</summary>
    private decimal RawTrail(decimal best)
    {
        decimal fraction = PercentFor(best) / 100m;
        return Math.Round(Short ? best * (1m + fraction) : best * (1m - fraction), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Called whenever the best price changes: moves the trailing stop forward, never back.</summary>
    private void UpdateTrail()
    {
        if (!_settings.TrailingStop)
        {
            return;
        }

        decimal raw = RawTrail(_best);
        _trail = _trail is null ? raw : Short ? Math.Min(_trail.Value, raw) : Math.Max(_trail.Value, raw);
    }

    /// <summary>
    /// The level at which the position is closed by the stop: the fixed stop itself until the target is reached (or always,
    /// without TrailingStop), then the trailing stop, which is always at least as protective as the fixed one.
    /// A normal position closes at or below it, a short one at or above it.
    /// </summary>
    public decimal CurrentStop => TrailingActive ? TrailingStopLevel : _settings.StopLevel;

    /// <summary>True when <paramref name="stop"/> is better protected than <paramref name="reference"/> (higher normally, lower when short).</summary>
    public bool IsTighter(decimal stop, decimal reference) => Short ? stop < reference : stop > reference;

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
                if (EntryCrossed(previous, ltp))
                {
                    State = StrategyState.Entering;
                    _best = ltp;
                    UpdateTrail();
                    return Decision.Enter;
                }

                return Decision.None;

            case StrategyState.InPosition:
                if (code != EntryCode)
                {
                    return Decision.None;
                }

                if (Short ? ltp < _best : ltp > _best)
                {
                    _best = ltp;
                    UpdateTrail();
                }

                if (!_targetBooked && (Short ? ltp <= _settings.TargetLevel : ltp >= _settings.TargetLevel))
                {
                    State = StrategyState.Exiting;
                    return _settings.TargetLots < _settings.Lots ? Decision.ExitTargetPart : Decision.ExitTarget;
                }

                if (Short ? ltp >= CurrentStop : ltp <= CurrentStop)
                {
                    State = StrategyState.Exiting;
                    return Decision.ExitStop;
                }

                return Decision.None;

            default:
                return Decision.None;
        }
    }

    /// <summary>
    /// Whether the price just moved through the entry level in the configured direction, without having already passed the
    /// target (or, for a short entered on a rise, the stop).
    /// </summary>
    private bool EntryCrossed(decimal previous, decimal ltp)
    {
        decimal entry = _settings.EntryLevel;
        if (!Short)
        {
            return previous < entry && ltp >= entry && ltp < _settings.TargetLevel;
        }

        return _settings.ShortEntryOnRise
            ? previous < entry && ltp >= entry && ltp < _settings.StopLevel
            : previous > entry && ltp <= entry && ltp > _settings.TargetLevel;
    }

    public void EntryPlaced(string code)
    {
        EntryCode = code;
        State = StrategyState.InPosition;
    }

    /// <summary>The target lots were closed; keep the rest, which now exit only at the stop, trailing from now on.</summary>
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