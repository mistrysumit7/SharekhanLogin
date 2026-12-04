namespace SharekhanLogin;

/// <summary>Settings for the NIFTY options strategy ("Strategy" object inside the "Sharekhan" section).</summary>
public sealed class StrategySettings
{
    /// <summary>When false, the app just streams the symbols in StreamSymbols as before.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>When true (the default) no order is sent; the order that WOULD be sent is printed instead.</summary>
    public bool DryRun { get; set; } = false;

    /// <summary>
    /// When false, no order is sent to Sharekhan. The strategy still runs on Sharekhan's (or Zerodha's) prices and
    /// every entry and exit is placed in the Zerodha account only, so Zerodha mirroring must be on. The Zerodha
    /// order is then the strategy's own order: if it fails, the strategy reacts as it would to a failed Sharekhan order.
    /// </summary>
    public bool PlaceSharekhanOrders { get; set; } = true;

    public string Underlying { get; set; } = "NIFTY";

    /// <summary>Candidate premium band: pick the CE and the PE whose price is inside it (closest to the middle).</summary>
    public decimal PickMin { get; set; } = 280;
    public decimal PickMax { get; set; } = 310m;

    /// <summary>Optional strike window, to limit how many instruments are subscribed during the scan.</summary>
    public int? StrikeFrom { get; set; } = 25000;
    public int? StrikeTo { get; set; } = 27000;

    /// <summary>Buy when a picked option's price crosses up through this level.</summary>
    public decimal EntryPrice { get; set; } = 327m;

    /// <summary>Sell (take profit) at or above this level.</summary>
    public decimal TargetPrice { get; set; } = 333;

    /// <summary>
    /// Sell (square off) at or below this level while in the position. Always active, from the moment of the entry, in every
    /// mode. With TrailingStop on, once the target is reached this is the lowest the trailing stop can ever be.
    /// </summary>
    public decimal StopPrice { get; set; } = 319;

    /// <summary>
    /// When true the stop starts trailing only AFTER the target is reached. Until then the fixed StopPrice protects all the
    /// lots. At TargetPrice half of the lots are sold (rounded up: 5 lots gives 3); the stop then sits TrailingStopPoints
    /// below the highest price reached for the rest, never moves down and never goes below StopPrice. With 1 lot (not split)
    /// the target sells it all, so only the fixed StopPrice applies.
    /// When false (the default) the whole position is sold at the target or at the fixed StopPrice, as before.
    /// </summary>
    public bool TrailingStop { get; set; } = true;

    /// <summary>
    /// How far below the highest price the trailing stop sits, in premium points. Null means EntryPrice - StopPrice, which
    /// is a wide gap with the usual StopPrice; set a small value here for a tight trailing stop.
    /// </summary>
    public decimal? TrailingStopPoints { get; set; } = 6;

    public decimal EffectiveTrailPoints => TrailingStopPoints ?? (EntryPrice - StopPrice);

    /// <summary>Lots sold at TargetPrice: all of them, or half (rounded up) when TrailingStop is on.</summary>
    public int TargetLots => TrailingStop ? LotSplit.TargetLots(Lots) : Lots;

    public int Lots { get; set; } = 2;//Only change this

    /// <summary>Contracts per lot. Check the current NIFTY lot size; NSE revises it from time to time.</summary>
    public int LotSize { get; set; } = 65;

    /// <summary>How long to listen to the whole expiry's prices before choosing the CE and PE.</summary>
    public int ScanSeconds { get; set; } = 20;

    /// <summary>Orders are limit orders this far through the market (buy above LTP, sell below), to fill quickly.</summary>
    public decimal LimitBuffer { get; set; } = 1m;

    // Order payload fields. Verify against Sharekhan's order documentation before DryRun = false.
    public string ProductType { get; set; } = "INVESTMENT";
    public string? InstrumentType { get; set; } = "OI";
    public string RmsCode { get; set; } = "ANY";

    /// <summary>Returns a readable problem description, or null if the settings are usable.</summary>
    public string? Validate()
    {
        if (PickMin > PickMax) return "PickMin must not be above PickMax.";
        if (!(StopPrice < EntryPrice && EntryPrice < TargetPrice))
            return "Need StopPrice < EntryPrice < TargetPrice.";
        if (Lots <= 0 || LotSize <= 0) return "Lots and LotSize must be positive.";
        if (TrailingStopPoints is <= 0) return "TrailingStopPoints must be positive (or leave it unset to use EntryPrice - StopPrice).";
        if (ScanSeconds <= 0) return "ScanSeconds must be positive.";
        if (string.IsNullOrWhiteSpace(Underlying)) return "Underlying is empty.";
        return null;
    }
}