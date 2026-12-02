namespace CryptoDecision.Shared.Signals;

/// <summary>
/// Which rule turns market data into an entry.
///
/// Numbering starts at 2 on purpose: removed modes held 0 and 1, and renumbering would
/// change what a stored integer or configured mode resolves to.
/// </summary>
public enum FlowEntryMode
{
    /// <summary>
    /// Buy the dip: go long once price has fallen at least
    /// <see cref="FlowSignalOptions.ReversalDropPct"/> over the last
    /// <see cref="FlowSignalOptions.ReversalBars"/> closed candles. Price only; long only.
    /// </summary>
    CandleReversal = 2,

    /// <summary>
    /// Enter with the heavier side of a bucket whose notional reaches
    /// <see cref="FlowSignalOptions.RatioHighVolumeUsd"/>. Price is not consulted.
    /// </summary>
    FlowRatio = 3,
}

/// <summary>Tunable thresholds for <see cref="CrossVenueFlowScorer"/>.</summary>
public sealed record FlowSignalOptions(

    /// <summary>Which rule decides an entry.</summary>
    FlowEntryMode EntryMode               = FlowEntryMode.FlowRatio,

    /// <summary>
    /// Minimum fall, in percent, over <see cref="ReversalBars"/> closed candles before
    /// <see cref="FlowEntryMode.CandleReversal"/> goes long.
    /// </summary>
    double  ReversalDropPct               = 0.60,

    /// <summary>Closed 15-minute candles the fall is measured over. 2 = 30 minutes.</summary>
    int     ReversalBars                  = 2,

    /// <summary>
    /// Refuse a dip entry when the mean filled-trade size over the rolling 15 minutes is
    /// below this many USD — a tape flooded with small orders. 0 disables it.
    /// </summary>
    decimal MinAvgTradeUsd                = 0m,

    /// <summary>
    /// For <see cref="FlowEntryMode.FlowRatio"/>: bucket notional at or above which an
    /// entry is taken with whichever side traded more. This is the rule's only trigger;
    /// 0 disables it entirely.
    /// </summary>
    decimal RatioHighVolumeUsd            = 20_000_000m,

    /// <summary>
    /// For <see cref="FlowEntryMode.FlowRatio"/>: minutes to wait after a bucket closes
    /// before trusting it, since late trades are still being folded in.
    /// </summary>
    int     RatioSettleMinutes            = 3,

    /// <summary>
    /// For <see cref="FlowEntryMode.CandleReversal"/>: rolling 15-minute notional at or
    /// above which the dip rule will not open a position. It is a maximum: a fall in a
    /// flush is the start of a move, not a dip. 0 disables the cap.
    /// </summary>
    decimal MaxEntryVolumeUsd             = 0m)
{
    /// <summary>
    /// How many closed buckets to load. The OFI exit window and the readiness view in
    /// sql/021 both depend on 48, so changing it is not a tidy-up.
    /// </summary>
    public int MinimumBars => 48;
}

/// <summary>One closed 15-minute bucket's market-wide aggressive-flow imbalance.</summary>
/// <param name="VolumeUsd">
/// Total notional behind the reading, so a caller can tell a real lean from an imbalance
/// measured on a nearly empty bucket.
/// </param>
public readonly record struct BucketOfi(DateTime Bucket, double Ofi, decimal VolumeUsd);

/// <summary>
/// Values written to bot_trades.entry_path. The position limits read them back, so a
/// typo here is a limit that silently never binds.
/// </summary>
public static class EntryPaths
{
    /// <summary>The bucket cleared RatioHighVolumeUsd; entry took the heavier side.</summary>
    public const string HighVolume = "HIGH_VOLUME";

    /// <summary>
    /// A news-print entry on the opposite side to the previous one, i.e. the flow turned
    /// over. Held for HighVolumeReversalMaxHoldMinutes instead of HighVolumeMaxHoldMinutes.
    /// </summary>
    public const string HighVolumeReversal = "HIGH_VOLUME_REVERSAL";

    /// <summary>
    /// Whether an entry_path is a news-print path. Every limit, target lock and hold leash
    /// must use this rather than compare against <see cref="HighVolume"/> directly.
    /// </summary>
    public static bool IsWaiver(string? entryPath) =>
        string.Equals(entryPath, HighVolume, StringComparison.Ordinal)
        || string.Equals(entryPath, HighVolumeReversal, StringComparison.Ordinal);
}

/// <summary>
/// The scorer's answer for one decision. <see cref="AbstainCode"/> is always set when not
/// actionable and comes from a small fixed vocabulary, so refusals can be counted.
/// </summary>
public sealed record FlowVerdict(
    bool     Actionable,
    string?  Side,
    double   AggregateOfi,
    double   AggregateZ,
    int      AgreeingVenues,
    int      ParticipatingVenues,
    double   DispersionBps,
    string   AbstainCode,
    string   Reason,

    /// <summary>
    /// Which path produced an actionable verdict (<see cref="EntryPaths"/>), or empty when
    /// the mode has only one. Persisted to bot_trades.entry_path; callers branch on this,
    /// never on <see cref="Reason"/>.
    /// </summary>
    string   EntryPath = "",

    /// <summary>
    /// How strongly the rule fired, in that rule's own units: percent move for
    /// CandleReversal, volume ratio for FlowRatio. Never compare across strategies.
    /// </summary>
    double   TriggerValue = 0.0)
{
    public static FlowVerdict Abstain(
        string code,
        string reason,
        double aggregateOfi = 0.0,
        double aggregateZ = 0.0,
        int agreeing = 0,
        int participating = 0,
        double dispersionBps = 0.0)
        => new(false, null, aggregateOfi, aggregateZ, agreeing, participating,
               dispersionBps, code, reason);
}

/// <summary>
/// Turns candles or per-venue 15-minute flow buckets into an entry verdict, or a named
/// refusal. A pure function: no state, no clock, no I/O. Abstaining is the normal outcome.
/// </summary>
public static class CrossVenueFlowScorer
{
    /// <summary>
    /// Scores the buy-the-dip rule. Flow fields on the verdict are zero because no flow is
    /// read: AggregateZ = 0 here means "not measured".
    /// </summary>
    /// <param name="candles">1-minute candles, oldest first.</param>
    /// <param name="nowUtc">Used to exclude the 15-minute bar still in progress.</param>
    public static FlowVerdict ScoreReversal(
        IReadOnlyList<Candle> candles, DateTime nowUtc, FlowSignalOptions options)
    {
        var dipBars = Math.Max(1, options.ReversalBars);
        var needed  = dipBars + 1;

        if (candles.Count == 0)
            return FlowVerdict.Abstain("NO_CANDLES", "No 1-minute candles available.");

        // Drop the bar still filling: a live bar's reading changes before it closes.
        var openBar = Buckets.OpenBucketUtc(nowUtc);

        var closed = Volatility.Resample(candles, 15).Where(c => c.OpenTime < openBar).ToList();

        if (closed.Count < needed)
            return FlowVerdict.Abstain(
                "NOT_ENOUGH_CANDLES",
                $"Only {closed.Count} closed 15-minute bar(s); {needed} needed to measure a " +
                $"{dipBars}-bar fall.");

        var now     = closed[^1].Close;
        var thenDip = closed[^(dipBars + 1)].Close;

        if (thenDip <= 0m)
            return FlowVerdict.Abstain("NO_CANDLES", "Reference close is not positive.");

        var dipMovePct = (double)((now - thenDip) / thenDip) * 100.0;

        var isDip = dipMovePct <= -options.ReversalDropPct;

        if (!isDip)
            return FlowVerdict.Abstain(
                "NO_SETUP",
                $"Over {dipBars} closed bar(s) price moved {dipMovePct:+0.00;-0.00}% against a " +
                $"-{options.ReversalDropPct:F2}% long threshold. Entering inside this band " +
                "measured negative at every horizon in both sample halves.");

        return new FlowVerdict(
            Actionable:          true,
            Side:                "LONG",
            AggregateOfi:        0.0,
            AggregateZ:          0.0,
            AgreeingVenues:      0,
            ParticipatingVenues: 0,
            DispersionBps:       0.0,
            AbstainCode:         "",
            Reason:              $"Price fell {dipMovePct:F2}% over {dipBars} closed 15m bar(s), past the " +
                                 $"{options.ReversalDropPct:F2}% threshold. Buying the dip; no order flow consulted.",
            TriggerValue:        Math.Abs(dipMovePct));
    }

    /// <summary>
    /// Aggregate OFI for each of the last <paramref name="count"/> CLOSED buckets,
    /// volume-weighted across venues, oldest first.
    ///
    /// The bucket still filling is dropped here so no caller can forget to: the
    /// aggregation worker rewrites it every two minutes. Returns fewer entries when
    /// history is short; callers must treat a short list as "unknown".
    /// </summary>
    public static IReadOnlyList<BucketOfi> OfiByClosedBucket(
        IReadOnlyDictionary<string, IReadOnlyList<FlowBar>> barsByVenue,
        DateTime nowUtc,
        int      count)
    {
        if (count <= 0 || barsByVenue.Count == 0) return [];

        var openBar = Buckets.OpenBucketUtc(nowUtc);

        var byBucket = new Dictionary<DateTime, (decimal Buy, decimal Sell)>();

        foreach (var bars in barsByVenue.Values)
        foreach (var bar in bars)
        {
            if (bar.BucketStart >= openBar) continue;

            byBucket.TryGetValue(bar.BucketStart, out var acc);
            byBucket[bar.BucketStart] =
                (acc.Buy + bar.BuyVolumeUsd, acc.Sell + bar.SellVolumeUsd);
        }

        return byBucket
            .OrderByDescending(kv => kv.Key)
            .Take(count)
            .OrderBy(kv => kv.Key)
            .Select(kv =>
            {
                var total = kv.Value.Buy + kv.Value.Sell;
                return new BucketOfi(
                    Bucket:     kv.Key,
                    Ofi:        total > 0m ? (double)((kv.Value.Buy - kv.Value.Sell) / total) : 0.0,
                    VolumeUsd:  total);
            })
            .ToList();
    }

    /// <summary>
    /// The rule for <see cref="FlowEntryMode.FlowRatio"/>: once the last closed bucket has
    /// settled and its notional reaches <see cref="FlowSignalOptions.RatioHighVolumeUsd"/>,
    /// enter with the heavier side.
    /// </summary>
    public static FlowVerdict ScoreFlowRatio(
        IReadOnlyDictionary<string, IReadOnlyList<FlowBar>> barsByVenue,
        DateTime nowUtc,
        FlowSignalOptions options)
    {
        var recent = OfiByClosedBucket(barsByVenue, nowUtc, 1);

        // Every verdict reports the same venue count, so the persisted column always means
        // the same thing.
        var venues = barsByVenue.Count;

        if (recent.Count == 0)
            return FlowVerdict.Abstain(
                "NO_CLOSED_BUCKET",
                "flow_bars_15m has no closed bucket for this symbol yet.",
                0.0, 0.0, 0, venues, 0.0);

        var bucket = recent[0];

        // Closed is not settled: late trades are folded in for a few minutes after close.
        var closedAt = bucket.Bucket.AddMinutes(15);
        var settled  = nowUtc - closedAt;

        if (settled < TimeSpan.FromMinutes(options.RatioSettleMinutes))
            return FlowVerdict.Abstain(
                "BUCKET_NOT_SETTLED",
                $"The {bucket.Bucket:HH:mm} bucket closed {settled.TotalMinutes:F1} min ago and " +
                $"the aggregation worker is still folding late trades into it. Waiting for " +
                $"{options.RatioSettleMinutes} min.",
                bucket.Ofi, 0.0, 0, venues, 0.0);

        // ofi = (b-s)/(b+s)  =>  b/s = (1+ofi)/(1-ofi). Only reported, never gated on.
        var ofi = bucket.Ofi;

        if (Math.Abs(ofi) >= 1.0)
            return FlowVerdict.Abstain(
                "ONE_SIDED_BUCKET",
                $"The {bucket.Bucket:HH:mm} bucket has no volume on one side at all, which is a " +
                "data fault rather than a market state.",
                ofi, 0.0, 0, venues, 0.0);

        var ratio = (1.0 + Math.Abs(ofi)) / (1.0 - Math.Abs(ofi));

        if (options.RatioHighVolumeUsd > 0m && bucket.VolumeUsd >= options.RatioHighVolumeUsd)
        {
            // With no dominant side, `ofi > 0 ? LONG : SHORT` would silently pick SHORT.
            if (ofi == 0.0)
                return FlowVerdict.Abstain(
                    "BUCKET_PERFECTLY_BALANCED",
                    $"The {bucket.Bucket:HH:mm} bucket traded " +
                    $"${bucket.VolumeUsd / 1_000_000m:F2}M with buy and sell exactly equal, so " +
                    "there is no dominant side to enter with.",
                    ofi, 0.0, 0, venues, 0.0);

            return new FlowVerdict(
                Actionable:          true,
                Side:                ofi > 0 ? "LONG" : "SHORT",
                AggregateOfi:        ofi,
                AggregateZ:          0.0,
                AgreeingVenues:      0,
                ParticipatingVenues: venues,
                DispersionBps:       0.0,
                AbstainCode:         "",
                Reason:              $"The {bucket.Bucket:HH:mm} bucket traded " +
                                     $"${bucket.VolumeUsd / 1_000_000m:F2}M, at or above the " +
                                     $"${options.RatioHighVolumeUsd / 1_000_000m:F1}M news-print " +
                                     "threshold, which is the only trigger this rule has. " +
                                     $"Entering WITH the heavier side at {ratio:F2}:1 " +
                                     $"{(ofi > 0 ? "buy" : "sell")} (OFI {ofi:+0.000;-0.000}) — a " +
                                     $"lead of {Math.Abs(ofi) * 100:F1}% of the bucket's notional. " +
                                     "Volume is the whole signal here; price is not consulted.",
                EntryPath:           EntryPaths.HighVolume,
                TriggerValue:        ratio);
        }

        return FlowVerdict.Abstain(
            "BELOW_NEWS_PRINT",
            $"The {bucket.Bucket:HH:mm} bucket traded " +
            $"${bucket.VolumeUsd / 1_000_000m:F2}M, under the " +
            $"${options.RatioHighVolumeUsd / 1_000_000m:F1}M news-print threshold. It leans " +
            $"{ratio:F2}:1 {(ofi > 0 ? "buy" : "sell")}, which this rule no longer acts on — " +
            "the ratio path was deleted on 2026-10-08 after H29 had held it at 999:1 since " +
            "09-28. Size is the only trigger.",
            ofi, 0.0, 0, venues, 0.0);
    }
}

/// <summary>
/// Exit-geometry defaults, shared so code outside BotService sees the same values.
/// appsettings and environment variables may override them.
/// </summary>
public static class FlowGeometryDefaults
{
    /// <summary>Minutes of 1-minute candles the ATR is measured over. 240 = 4 hours.</summary>
    public const int AtrLookbackMinutes = 240;

    /// <summary>Bar size the true range is resampled to before taking a median.</summary>
    public const int AtrBarMinutes = 15;

    /// <summary>
    /// Stop distance as a multiple of ATR. In practice <see cref="MinStopPct"/> is always
    /// wider, so the floor decides the stop.
    /// </summary>
    public const double StopAtrMultiple = 1.5;

    /// <summary>
    /// Target distance as a multiple of the stop distance. Production overrides this to
    /// 1.0 through <c>*__TargetRiskMultiple</c>.
    /// </summary>
    public const double TargetRiskMultiple = 2.0;

    /// <summary>
    /// Hours a position may be held. The live cap is <c>bot_config.max_hold_minutes</c>;
    /// <see cref="CryptoDecision.Shared.Bot.BotOptions.MaxHoldMinutes"/> derives its default from this.
    /// </summary>
    public const double MaxHoldHours = 12.0;

    /// <summary>
    /// Floor under the stop distance, as a fraction of entry: keeps the stop outside the
    /// market's ordinary noise.
    /// </summary>
    public const decimal MinStopPct = 0.020m;

    /// <summary>Minimum post-fee reward:risk for a signal to become a trade.</summary>
    public const decimal MinRewardRisk = 0.5m;
}
