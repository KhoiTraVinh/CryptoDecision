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
    public string?   CloseReason { get; set;  }             // e.g. TP, SL, EXCHANGE_SL, TIMEOUT, HV_REGIME

    /// <summary>
    /// Which entry path opened this position (see EntryPaths). Null means unknown, never
    /// a particular path, so an unmarked row cannot consume a path-limited slot.
    /// </summary>
    public string?   EntryPath   { get; set;  }

    /// <summary>
    /// Best price since entry: the high for a LONG, the low for a SHORT. Read by the
    /// dynamic widening and the ratchet.
    /// </summary>
    public decimal?  PeakPrice   { get; set;  }

    // Mode and Exchange travel with the trade because paper_mode can flip while positions
    // are open, and an exit must go back to the venue its entry filled on.

    /// <summary>PAPER = simulated fill. LIVE = a real order was placed and real funds moved.</summary>
    public string    Mode         { get; init; } = "PAPER";

    /// <summary>Venue the order was placed on, or the price source for a paper fill.</summary>
    public string    Exchange     { get; init; } = "BINANCE";

    /// <summary>Exchange order id of the entry order. Null for paper trades.</summary>
    public string?   EntryOrderId { get; init; }

    /// <summary>Exchange order id of the exit order. Null for paper and still-open trades.</summary>
    public string?   ExitOrderId  { get; set;  }

    /// <summary>
    /// OKX algoId of the OCO take-profit/stop-loss order guarding this position. Persisted
    /// so it survives a restart. A bot-driven exit must cancel it first, or the orphaned
    /// OCO will later try to sell a position that is gone.
    /// </summary>
    public string?   ExitAlgoId   { get; set;  }

    /// <summary>
    /// Fees actually charged, in USD: entry fee while open, entry plus exit once closed.
    /// Null for paper trades, whose fee is modelled inside the P&amp;L.
    /// </summary>
    public decimal?  FeeUsd       { get; set;  }

    /// <summary>Leverage and margin mode at entry. Null for paper and spot trades.</summary>
    public decimal?  Leverage    { get; init; }
    public string?   MarginMode  { get; init; }

    // Exit levels are absolute prices fixed at entry and never re-derived: recomputing
    // from a newer ATR or from bot_config would move the stop under an open position.
    // Null means the configured percentages apply.

    /// <summary>Price at which this position closes for a loss. Null = use config.</summary>
    public decimal? StopPrice     { get; set; }

    /// <summary>Price at which this position closes for a profit. Null = use config.</summary>
    public decimal? TargetPrice   { get; set; }

    /// <summary>ATR as a percent of price when the geometry was set.</summary>
    public decimal? AtrPctAtEntry { get; init; }

    /// <summary>
    /// Where the dynamic widening currently has the barriers, or null. Written for an
    /// operator to read and never read back: <see cref="StopPrice"/> and
    /// <see cref="TargetPrice"/> stay the anchor, or the scale would compound every cycle.
    /// </summary>
    public decimal? DynamicStopPrice   { get; set; }

    /// <inheritdoc cref="DynamicStopPrice"/>
    public decimal? DynamicTargetPrice { get; set; }

    /// <summary>True when this trade committed real funds.</summary>
    public bool IsLive => Mode == "LIVE";

    /// <summary>Whether this position carries its own stop and target prices.</summary>
    public bool HasGeometry => StopPrice is > 0m && TargetPrice is > 0m;
}

/// <summary>
/// One account's bot configuration, read from its bot_config row on every poll.
/// </summary>
/// <remarks>
/// A record so a variant can be made with <c>opts with { ... }</c> without resetting the
/// other fields. Defaults match production, because a default only surfaces when a row is
/// missing a column or BotOptions is built directly — exactly when nobody is watching.
/// </remarks>
public sealed record BotOptions
{
    /// <remarks>
    /// The one default that deliberately differs from production: code that builds
    /// BotOptions without the database must not be holding a started bot.
    /// </remarks>
    public bool         Enabled                  { get; set; } = false;
    public bool         PaperMode                { get; set; } = true;
    public string       Symbol                   { get; set; } = "SOLUSDT";
    public string       Exchange                 { get; set; } = "OKX";
    public List<string> ActiveStrategies         { get; set; } = ["XVENUE_FLOW"];
    public decimal      CapitalUsd               { get; set; } = 30m;

    /// <summary>Number of concurrent positions per strategy.</summary>
    public int          MaxOpenTradesPerStrategy { get; set; } = 2;

    /// <summary>
    /// Concurrent positions allowed on the same side. 0 disables. Requires the venue to keep
    /// sides separate (OKX long_short_mode); in net mode an opposite order would reduce the
    /// existing position instead.
    /// </summary>
    public int          MaxOpenPerSide           { get; set; } = 1;

    /// <summary>
    /// Minutes to refuse a new entry on a side after the last trade on that side lost.
    /// 0 disables.
    /// </summary>
    public int          SameSideLossBlockMinutes { get; set; } = 60;

    /// <summary>
    /// Order notional in USD, set from the app. 0 falls back to risk-based sizing. Always
    /// capped by Okx:MaxOrderNotionalUsd.
    /// </summary>
    public decimal      FixedNotionalUsd { get; set; } = 0m;

    /// <summary>
    /// Concurrent positions opened through the news-print waiver. 0 disables. Separate from
    /// MaxOpenPerSide because both sides of one event can qualify.
    /// </summary>
    public int          MaxOpenHighVolume        { get; set; } = 1;

    /// <summary>
    /// Minutes after a news-print position exits at target during which that path will not
    /// re-enter on the same side. An opposite-side entry clears the lock immediately;
    /// 0 = never expires on its own.
    /// </summary>
    public int          HighVolumeTpLockMinutes  { get; set; } = 240;

    /// <summary>
    /// While a news-print position is open, close and suspend every other strategy. Keyed
    /// on the strategy holding the position. Can be switched off live with an UPDATE.
    /// </summary>
    public bool         SuspendOnHighVolume      { get; set; } = true;

    /// <summary>
    /// Concurrent open positions across every strategy for the configured symbol. 0 disables.
    /// Slots are first come, first served.
    /// </summary>
    public int          MaxOpenTotal             { get; set; } = 5;

    /// <remarks>
    /// Only used when a strategy supplies no stop distance, and by RiskEngine's exposure
    /// estimate. Otherwise <see cref="RiskPctPerTrade"/> decides the notional.
    /// </remarks>
    public decimal PositionPctOfCapital{ get; set; } = 0.10m;   // 10% per trade (1/10th)

    /// <summary>
    /// Fraction of capital to lose if the stop is hit: the sizing rule whenever the strategy
    /// supplies a stop distance. Okx:MaxOrderNotionalUsd can only lower the result.
    /// </summary>
    public decimal RiskPctPerTrade    { get; set; } = 0.005m;   // 0.5% of capital at risk

    // Used only by positions without stored geometry. RiskEngine re-derives the fee-aware
    // expectancy from whatever is configured and refuses impossible setups.

    /// <summary>Take profit. Must clear the round-trip fee by a wide enough margin to be worth taking.</summary>
    public decimal TakeProfitPct  { get; set; } = 0.02m;   // +2.0%
    /// <summary>Stop loss. Kept below take profit so the reward:risk ratio is not inverted.</summary>
    public decimal StopLossPct    { get; set; } = 0.015m;  // -1.5%

    /// <summary>
    /// Maximum hold before the timeout closes a position, in minutes. Derived from
    /// <see cref="Signals.FlowGeometryDefaults.MaxHoldHours"/> so the two cannot drift.
    /// </summary>
    public int     MaxHoldMinutes { get; set; } =
        (int)(Signals.FlowGeometryDefaults.MaxHoldHours * 60);   // 720 — 12 hours

    /// <summary>
    /// Maximum hold for a news-print entry, in place of <see cref="MaxHoldMinutes"/>.
    /// Applies by entry path, not strategy; closes as HV_TIMEOUT. 0 falls back.
    /// </summary>
    public int     HighVolumeMaxHoldMinutes { get; set; } = 60;

    /// <summary>
    /// Maximum hold for a <see cref="Signals.EntryPaths.HighVolumeReversal"/> entry, in place
    /// of <see cref="HighVolumeMaxHoldMinutes"/>. 0 falls back to that one.
    /// </summary>
    public int     HighVolumeReversalMaxHoldMinutes { get; set; } = 180;

    /// <summary>
    /// Cooldown between entries in seconds. 900 = one 15-minute bucket: the signal cannot
    /// change before the next bucket closes.
    /// </summary>
    public int     CooldownSeconds{ get; set; } = 900;     // 15 minutes — one bucket

    public decimal DailyLossLimitPct   { get; set; } = 0.15m;  // -15% of capital/day

    /// <summary>
    /// Losing trades in a row, on one strategy, before the bot disables itself.
    /// </summary>
    public int MaxConsecutiveLosses { get; set; } = 15;

    /// <summary>Seconds between evaluation cycles — the granularity of every bot-side exit.</summary>
    public int     EvalIntervalSeconds { get; set; } = 30;

    /// <summary>Scale the stop and target outward with the trade's favourable excursion.</summary>
    public bool    UseDynamicTpSl      { get; set; } = false;

    /// <summary>
    /// Ceiling on entries opened per UTC day for this symbol and mode. Bounds round-trip
    /// cost rather than risk. 0 disables.
    /// </summary>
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

/// <param name="Composite">The strategy's headline score at decision time, persisted as a number.</param>
/// <param name="Geometry">
/// Stop and target derived from the volatility reading behind this entry, or null for the
/// configured percentages. Carried on the decision so the position is sized and protected
/// against the same stop.
/// </param>
/// <param name="Flow">The verdict behind this decision, when there was one.</param>
public sealed record EntryDecision(
    bool     Pass,
    string   Side       = "BUY",
    string?  Rationale  = null,
    decimal? Composite  = null,
    CryptoDecision.Shared.Signals.StopGeometry? Geometry = null,
    CryptoDecision.Shared.Signals.FlowVerdict?  Flow     = null);

/// <summary>
/// How long the bot may go without starting an evaluation before it counts as stalled.
/// Shared by the cycle budget and the health check so they cannot disagree.
/// </summary>
public static class BotLiveness
{
    /// <summary>Four intervals, with a 240-second floor.</summary>
    public static TimeSpan StaleAfter(int evalIntervalSeconds) =>
        TimeSpan.FromSeconds(Math.Max(240, evalIntervalSeconds * 4));
}
