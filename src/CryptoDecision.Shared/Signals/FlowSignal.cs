namespace CryptoDecision.Shared.Signals;

/// <summary>
/// HV trigger: trades in the last <see cref="CountWindowMinutes"/> reach
/// <see cref="TradeCountSurgeMultiple"/> x normal while 15-minute volume is at least
/// <see cref="MinVolumeUsd"/>, and the surge is spot-led (<see cref="MaxPerpSpotRatio"/>).
/// </summary>
/// <param name="TradeCountSurgeMultiple">Multiple of the 7-day median trade rate. 0 = off.</param>
/// <param name="CountWindowMinutes">Window the trade count is taken over.</param>
/// <param name="MinVolumeUsd">15-minute volume, all venues, the surge must come with.</param>
/// <param name="MaxPerpSpotRatio">
/// Enter only when Binance perp volume over 15 minutes is under this multiple of Binance spot
/// volume: a perp-led surge is leverage, a spot-led one is real buying or selling. On two years
/// of SOL it kept 245 of 545 entries and turned +$18 into +$63; it did not hold on BTC or ETH.
/// 0 = off.
/// </param>
/// <param name="TriggerVenuesCsv">
/// Spot venues the trade count and volume are summed over. A venue added to ingestion stays
/// out until it has 7 days of history: the baseline is a 7-day median, so adding it early
/// inflates the multiple, and the baseline needs every listed venue in a bucket.
/// </param>
public sealed record FlowSignalOptions(
    double  TradeCountSurgeMultiple = 4.0,
    int     CountWindowMinutes      = 5,
    decimal MinVolumeUsd            = 3_300_000m,
    double  MaxPerpSpotRatio        = 5.0,
    string  TriggerVenuesCsv        = "BINANCE,OKX,BYBIT")
{
    public string[] TriggerVenues => TriggerVenuesCsv
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(v => v.ToUpperInvariant())
        .Distinct()
        .ToArray();
}

/// <summary>Values of bot_trades.entry_path. The position limits read them back.</summary>
public static class EntryPaths
{
    public const string TradeCount         = "TRADE_COUNT";

    /// <summary>The former volume-only trigger; open and recent rows still carry it.</summary>
    public const string HighVolume         = "HIGH_VOLUME";

    /// <summary>An HV entry opposite to the previous one: the flow turned. Has its own hold limit.</summary>
    public const string HighVolumeReversal = "HIGH_VOLUME_REVERSAL";

    /// <summary>Whether a path is HV. Limits, target lock and hold use this, never a direct compare.</summary>
    public static bool IsHighVolume(string? entryPath) =>
        entryPath is HighVolume or HighVolumeReversal or TradeCount;
}

/// <summary>
/// One decision. <see cref="AbstainCode"/> is set whenever it is not actionable.
/// </summary>
/// <param name="Ofi">Buy/sell imbalance behind the decision, in [-1, 1].</param>
/// <param name="Venues">Venues with data, persisted with the verdict.</param>
/// <param name="EntryPath">Which trigger fired (<see cref="EntryPaths"/>); written to bot_trades.</param>
/// <param name="TriggerValue">How strongly it fired, in the trigger's own units.</param>
/// <param name="PerpSpotRatio">Binance perp over spot volume at the trigger; null when unknown.</param>
public sealed record FlowVerdict(
    bool    Actionable,
    string? Side,
    double  Ofi,
    int     Venues,
    string  AbstainCode,
    string  Reason,
    string  EntryPath    = "",
    double  TriggerValue = 0.0,
    double? PerpSpotRatio = null)
{
    /// <summary>The trigger fired and picked a side, but a filter refused it. Recorded, never traded.</summary>
    public bool IsFilteredSignal => !Actionable && Side is not null;

    public static FlowVerdict Abstain(string code, string reason, double ofi = 0.0, int venues = 0) =>
        new(false, null, ofi, venues, code, reason);

    public static FlowVerdict Enter(
        string side, double ofi, int venues, string entryPath, double trigger, double? perpSpotRatio, string reason) =>
        new(true, side, ofi, venues, "", reason, entryPath, trigger, perpSpotRatio);

    public static FlowVerdict Filtered(
        string code, string side, double ofi, int venues, string entryPath, double trigger,
        double? perpSpotRatio, string reason) =>
        new(false, side, ofi, venues, code, reason, entryPath, trigger, perpSpotRatio);
}

/// <summary>Exit-geometry defaults; appsettings and env vars may override them.</summary>
public static class FlowGeometryDefaults
{
    /// <summary>Minutes of 1-minute candles the ATR is measured over.</summary>
    public const int AtrLookbackMinutes = 240;

    /// <summary>Bar size the true range is resampled to.</summary>
    public const int AtrBarMinutes = 15;

    /// <summary>Stop as a multiple of ATR. <see cref="MinStopPct"/> is wider in practice, so it decides.</summary>
    public const double StopAtrMultiple = 1.5;

    /// <summary>Target as a multiple of the stop (TARGET_RISK_MULTIPLE).</summary>
    public const double TargetRiskMultiple = 2.0;

    /// <summary>Default for bot_config.max_hold_minutes.</summary>
    public const double MaxHoldHours = 12.0;

    /// <summary>Floor under the stop distance, as a fraction of entry.</summary>
    public const decimal MinStopPct = 0.020m;

    /// <summary>Minimum post-fee reward:risk for a signal to become a trade.</summary>
    public const decimal MinRewardRisk = 0.5m;
}
