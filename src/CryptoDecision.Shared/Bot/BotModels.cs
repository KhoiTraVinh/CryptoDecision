namespace CryptoDecision.Shared.Bot;

public sealed record BotTrade
{
    public long      Id          { get; init; }
    public string    Symbol      { get; init; } = "";
    public string    Side        { get; init; } = "BUY";
    public string    Strategy    { get; set; }  = "UNKNOWN";
    public decimal   EntryPrice  { get; set;  }
    public decimal?  ExitPrice   { get; set;  }
    public decimal   Quantity    { get; set;  }
    public decimal   NotionalUsd { get; set;  }
    public decimal?  PnlUsd      { get; set;  }
    public decimal?  PnlPct      { get; set;  }
    public string    Status      { get; set;  } = "OPEN";   // OPEN | CLOSED | STOPPED
    public DateTime  OpenedAt    { get; init; }
    public DateTime? ClosedAt    { get; set;  }
    public string?   CloseReason { get; set;  }             // e.g. TP, SL, EXCHANGE_SL, EXCHANGE_TP, HV_TIMEOUT

    /// <summary>Entry path that opened this position (see EntryPaths); null = unknown.</summary>
    public string?   EntryPath   { get; set;  }

    // Mode and Exchange travel with the trade: an exit must go back to the venue its entry used.

    /// <summary>PAPER = simulated fill. LIVE = real order, real funds.</summary>
    public string    Mode         { get; init; } = "PAPER";

    /// <summary>Venue the order was placed on, or the price source for a paper fill.</summary>
    public string    Exchange     { get; init; } = "BINANCE";

    /// <summary>Exchange order id of the entry order. Null for paper trades.</summary>
    public string?   EntryOrderId { get; init; }

    /// <summary>Exchange order id of the exit order. Null for paper and still-open trades.</summary>
    public string?   ExitOrderId  { get; set;  }

    /// <summary>
    /// OKX algoId of the OCO guarding this position. A bot-driven exit must cancel it first,
    /// or the orphaned OCO later sells a position that is gone.
    /// </summary>
    public string?   ExitAlgoId   { get; set;  }

    /// <summary>Fees charged in USD (entry, plus exit once closed). Null for paper trades.</summary>
    public decimal?  FeeUsd       { get; set;  }

    /// <summary>Leverage and margin mode at entry. Null for paper and spot trades.</summary>
    public decimal?  Leverage    { get; init; }
    public string?   MarginMode  { get; init; }

    // Fixed at entry and never re-derived, so the stop cannot move under an open position.

    /// <summary>Price at which this position closes for a loss. Null = use config.</summary>
    public decimal? StopPrice     { get; set; }

    /// <summary>Price at which this position closes for a profit. Null = use config.</summary>
    public decimal? TargetPrice   { get; set; }

    /// <summary>ATR as a percent of price when the geometry was set.</summary>
    public decimal? AtrPctAtEntry { get; init; }

    /// <summary>True when this trade committed real funds.</summary>
    public bool IsLive => Mode == "LIVE";

    /// <summary>Whether this position carries its own stop and target prices.</summary>
    public bool HasGeometry => StopPrice is > 0m && TargetPrice is > 0m;
}

/// <summary>One account's bot configuration, read from bot_config. Defaults match production.</summary>
public sealed record BotOptions
{
    /// <remarks>Off by default: BotOptions built without the database must not start a bot.</remarks>
    public bool         Enabled                  { get; set; } = false;
    public bool         PaperMode                { get; set; } = true;
    public string       Symbol                   { get; set; } = "SOLUSDT";
    public string       Exchange                 { get; set; } = "OKX";
    public List<string> ActiveStrategies         { get; set; } = ["XVENUE_FLOW"];
    public decimal      CapitalUsd               { get; set; } = 30m;

    /// <summary>Number of concurrent positions per strategy.</summary>
    public int          MaxOpenTradesPerStrategy { get; set; } = 2;

    /// <summary>
    /// Concurrent positions allowed on the same side; 0 disables. Needs OKX long_short_mode,
    /// since in net mode an opposite order reduces the existing position.
    /// </summary>
    public int          MaxOpenPerSide           { get; set; } = 1;

    /// <summary>Minutes to refuse a side after its last trade lost; 0 disables.</summary>
    public int          SameSideLossBlockMinutes { get; set; } = 60;

    /// <summary>
    /// Minutes a strategy refuses any entry after one of its trades closed at its stop
    /// (SL or EXCHANGE_SL); 0 disables.
    /// </summary>
    public int          StopLossBlockMinutes     { get; set; } = 720;

    /// <summary>Order notional in USD set from the app; 0 = risk-based sizing. Capped by Okx:MaxOrderNotionalUsd.</summary>
    public decimal      FixedNotionalUsd { get; set; } = 0m;

    /// <summary>
    /// Concurrent HV-path positions; 0 disables. Separate from MaxOpenPerSide because both
    /// sides of one event can qualify.
    /// </summary>
    public int          MaxOpenHighVolume        { get; set; } = 1;

    /// <summary>
    /// Minutes after an HV target exit during which the same side will not re-enter.
    /// An opposite-side entry clears it; 0 = never expires.
    /// </summary>
    public int          HighVolumeTpLockMinutes  { get; set; } = 240;

    /// <summary>Fraction of capital lost if the stop is hit; sizes every entry with a stop.</summary>
    public decimal RiskPctPerTrade    { get; set; } = 0.005m;

    // Only for positions without stored geometry.
    public decimal TakeProfitPct  { get; set; } = 0.02m;
    public decimal StopLossPct    { get; set; } = 0.015m;

    /// <summary>Maximum hold in minutes, derived from FlowGeometryDefaults so the two cannot drift.</summary>
    public int     MaxHoldMinutes { get; set; } =
        (int)(Signals.FlowGeometryDefaults.MaxHoldHours * 60);

    /// <summary>Maximum hold for an HV entry (closes as HV_TIMEOUT); 0 falls back to MaxHoldMinutes.</summary>
    public int     HighVolumeMaxHoldMinutes { get; set; } = 60;

    /// <summary>Maximum hold for a HIGH_VOLUME_REVERSAL entry; 0 falls back to HighVolumeMaxHoldMinutes.</summary>
    public int     HighVolumeReversalMaxHoldMinutes { get; set; } = 180;

    /// <summary>Cooldown between entries in seconds; one 15-minute bucket by default.</summary>
    public int     CooldownSeconds{ get; set; } = 900;

    public decimal DailyLossLimitPct   { get; set; } = 0.15m;

    /// <summary>Losing trades in a row, on one strategy, before the bot disables itself.</summary>
    public int MaxConsecutiveLosses { get; set; } = 15;

    /// <summary>
    /// Start of the MAX_DRAWDOWN window (UTC); trades closed before it do not count. Stamped
    /// when that breaker trips, so a re-enable starts fresh. Null = every trade.
    /// </summary>
    public DateTime? DrawdownSince { get; set; }

    /// <summary>Seconds between evaluation cycles — the granularity of every bot-side exit.</summary>
    public int     EvalIntervalSeconds { get; set; } = 30;

    /// <summary>Entries allowed per UTC day for this symbol and mode; 0 disables.</summary>
    public int     MaxEntriesPerDay       { get; set; } = 20;
}

/// <summary>In-process runtime status of the bot.</summary>
public sealed record BotStatus(
    bool      IsRunning,
    bool      PaperMode,
    string    Symbol,
    decimal   CapitalUsd,
    decimal   TotalPnlUsd,
    decimal   TotalPnlPct,
    int       TotalTrades,
    int       WinCount,
    int       LossCount,
    int       OpenTradeCount,
    DateTime? LastEvalAt
);

/// <param name="Geometry">Stop and target the position is sized and protected with; null = bot_config percentages.</param>
/// <param name="Flow">The verdict behind this decision, when there was one.</param>
public sealed record EntryDecision(
    bool     Pass,
    string   Side       = "BUY",
    string?  Rationale  = null,
    CryptoDecision.Shared.Signals.StopGeometry? Geometry = null,
    CryptoDecision.Shared.Signals.FlowVerdict?  Flow     = null);

/// <summary>How long without an evaluation before the bot counts as stalled.</summary>
public static class BotLiveness
{
    /// <summary>Four intervals, with a 240-second floor.</summary>
    public static TimeSpan StaleAfter(int evalIntervalSeconds) =>
        TimeSpan.FromSeconds(Math.Max(240, evalIntervalSeconds * 4));
}
