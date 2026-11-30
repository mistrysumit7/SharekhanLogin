namespace SharekhanLogin;

/// <summary>Settings for the NIFTY options strategy ("Strategy" object inside the "Sharekhan" section).</summary>
public sealed class StrategySettings
{
    /// <summary>When false, the app just streams the symbols in StreamSymbols as before.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>When true (the default) no order is sent; the order that WOULD be sent is printed instead.</summary>
    public bool DryRun { get; set; } = false;

    public string Underlying { get; set; } = "NIFTY";

    /// <summary>Candidate premium band: pick the CE and the PE whose price is inside it (closest to the middle).</summary>
    public decimal PickMin { get; set; } = 100m;
    public decimal PickMax { get; set; } = 130m;

    /// <summary>Optional strike window, to limit how many instruments are subscribed during the scan.</summary>
    public int? StrikeFrom { get; set; } = 25000;
    public int? StrikeTo { get; set; } = 27000;

    /// <summary>Buy when a picked option's price crosses up through this level.</summary>
    public decimal EntryPrice { get; set; } = 127m;

    /// <summary>Sell (take profit) at or above this level.</summary>
    public decimal TargetPrice { get; set; } = 132;

    /// <summary>Sell (square off) at or below this level while in the position.</summary>
    public decimal StopPrice { get; set; } = 80;

    public int Lots { get; set; } = 1;//Only change this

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
        if (ScanSeconds <= 0) return "ScanSeconds must be positive.";
        if (string.IsNullOrWhiteSpace(Underlying)) return "Underlying is empty.";
        return null;
    }
}
