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

    /// <summary>
    /// When true (the default) the downloaded contract lists (the Sharekhan F&O scrip master, Zerodha's NFO instruments and
    /// Motilal Oswal's NSEFO scrip master) are saved in the contract_cache folder, one file per list per day, and a later run
    /// on the same day reads the file instead of downloading the list again. Set it to false to always download, or delete
    /// a file in that folder to refresh just that list.
    /// </summary>
    public bool UseContractCache { get; set; } = true;

    /// <summary>Candidate premium band: pick the CE and the PE whose price is inside it (closest to the middle).</summary>
    public decimal PickMin { get; set; } = 280m;
    public decimal PickMax { get; set; } = 320m;

    /// <summary>Optional strike window, to limit how many instruments are subscribed during the scan.</summary>
    public int? StrikeFrom { get; set; } = 25000;
    public int? StrikeTo { get; set; } = 27000;

    /// <summary>Buy when a picked option's price crosses up through this level.</summary>
    public decimal EntryPrice { get; set; } = 317m;

    /// <summary>Sell (take profit) at or above this level.</summary>
    public decimal TargetPrice { get; set; } = 323;

    public decimal StopPrice { get; set; } = 250;




    public int Lots { get; set; } = 2;//Only change this

    /// <summary>Contracts per lot. Check the current NIFTY lot size; NSE revises it from time to time.</summary>
    public int LotSize { get; set; } = 65;



    // ---- Short selling (sell first, buy back later) -------------------------------------------------------------------
    // Example: sell a CE at 150, the premium falls to 145, buy it back at 145: a profit of 5 points.
    // With ShortSell on, the Short* values below are used INSTEAD of PickMin/PickMax/EntryPrice/TargetPrice/StopPrice, which
    // are left alone for the normal (buy first) strategy. Target lots and the trailing stop work as in the normal strategy,
    // mirrored: the target is below the entry, the stop is above it and trails DOWN after the target.



    /// <summary>
    /// When true the strategy sells an option first (short sell) and buys it back at the target or the stop. When false (the
    /// default) it buys first and sells later, as before. A short option position needs margin in every account.
    /// </summary>
    public bool ShortSell { get; set; } = false;

    /// <summary>Short selling: candidate premium band. Choose it above ShortEntryPrice when the entry is a fall to that price.</summary>
    public decimal ShortPickMin { get; set; } = 150m;
    public decimal ShortPickMax { get; set; } = 180m;

    /// <summary>
    /// Short selling: sell when a picked option's price falls down through this level (or, with ShortEntryOnRise, rises up to it).
    /// </summary>
    public decimal ShortEntryPrice { get; set; } = 185m;

    /// <summary>When true, the short entry is a rise up to ShortEntryPrice (selling a rally) instead of a fall down to it.</summary>
    public bool ShortEntryOnRise { get; set; } = true;

    /// <summary>Short selling: buy back (take profit) at or below this level. Must be below ShortEntryPrice.</summary>
    public decimal ShortTargetPrice { get; set; } = 178m;

    /// <summary>
    /// Short selling: buy back (square off) at or above this level while in the position. Always active, from the moment of the
    /// entry. With TrailingStop on, after the target this is the highest the trailing stop can ever be. Must be above ShortEntryPrice.
    /// </summary>
    public decimal ShortStopPrice { get; set; } = 220m;

    // The values the strategy really uses: the normal ones, or the Short* ones when ShortSell is on.
    public decimal PickLow => ShortSell ? ShortPickMin : PickMin;
    public decimal PickHigh => ShortSell ? ShortPickMax : PickMax;
    public decimal EntryLevel => ShortSell ? ShortEntryPrice : EntryPrice;
    public decimal TargetLevel => ShortSell ? ShortTargetPrice : TargetPrice;
    public decimal StopLevel => ShortSell ? ShortStopPrice : StopPrice;

    /// <summary>
    /// When true the stop starts trailing only AFTER the target is reached. Until then the fixed StopPrice protects all the
    /// lots. At TargetPrice half of the lots are sold (rounded up: 5 lots gives 3); the stop then sits TrailingStopPoints
    /// below the highest price reached for the rest, never moves down and never goes below StopPrice. With 1 lot (not split)
    /// the target sells it all, so only the fixed StopPrice applies.
    /// Short selling is the mirror image: half of the lots are bought back at ShortTargetPrice, then the stop sits
    /// TrailingStopPoints above the lowest price reached, never moves up and never goes above ShortStopPrice.
    /// When false (the default) the whole position is closed at the target or at the fixed stop, as before.
    /// </summary>
    public bool TrailingStop { get; set; } = true;

    /// <summary>
    /// How far from the best price (the highest, or the lowest when short selling) the trailing stop sits, in premium points.
    /// Null means the distance between the entry and the stop, which is a wide gap with the usual stop; set a small value here
    /// for a tight trailing stop.
    /// </summary>
    public decimal? TrailingStopPoints { get; set; } = 6;

    public decimal EffectiveTrailPoints => TrailingStopPoints ?? Math.Abs(EntryLevel - StopLevel);

    /// <summary>Lots sold at TargetPrice: all of them, or half (rounded up) when TrailingStop is on.</summary>
    public int TargetLots => TrailingStop ? LotSplit.TargetLots(Lots) : Lots;

  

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
        if (ShortSell)
        {
            if (ShortPickMin > ShortPickMax) return "ShortPickMin must not be above ShortPickMax.";
            if (!(ShortTargetPrice < ShortEntryPrice && ShortEntryPrice < ShortStopPrice))
                return "Short selling needs ShortTargetPrice < ShortEntryPrice < ShortStopPrice.";
        }
        else
        {
            if (PickMin > PickMax) return "PickMin must not be above PickMax.";
            if (!(StopPrice < EntryPrice && EntryPrice < TargetPrice))
                return "Need StopPrice < EntryPrice < TargetPrice.";
        }

        if (Lots <= 0 || LotSize <= 0) return "Lots and LotSize must be positive.";
        if (TrailingStopPoints is <= 0) return "TrailingStopPoints must be positive (or leave it unset to use the distance between the entry and the stop).";
        if (ScanSeconds <= 0) return "ScanSeconds must be positive.";
        if (string.IsNullOrWhiteSpace(Underlying)) return "Underlying is empty.";
        return null;
    }
}
