using CryptoDecision.BotService.Bot;
using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Strategies;

/// <summary>
/// HV, the news-print rule: once spot volume across the three venues reaches
/// <see cref="FlowSignalOptions.RatioHighVolumeUsd"/> in 15 minutes, enter with the side
/// that traded more. Exits on a stop and target fixed at entry, or on the hold limit.
///
/// Entry conditions are conjunctive and each can veto with a named reason, so a strong
/// reading on one input can never carry an entry past another that is absent or stale.
/// </summary>
public sealed class CrossVenueFlowStrategy(
    IFlowBarRepository              flowRepo,
    FlowStrategyOptions             tuning,
    ILogger<CrossVenueFlowStrategy> log) : ITradingStrategy
{
    /// <summary>Default name, used when the options block does not set one.</summary>
    public const string StrategyName = "XVENUE_FLOW";

    /// <summary>This instance's name. Every per-strategy limit in TradingBotService keys off it.</summary>
    public string Name => tuning.Name;

    /// <inheritdoc />
    public string DescribeRule() =>
        (tuning.Signal.RatioHighVolumeUsd > 0m
            ? $"15 minutes of spot volume >= ${tuning.Signal.RatioHighVolumeUsd / 1_000_000m:F1}M " +
              "(read live off raw trades, or from a closed bucket after " +
              $"{tuning.Signal.RatioSettleMinutes} min) -> enter WITH the heavier side. "
            : "RatioHighVolumeUsd is 0, so THIS STRATEGY CANNOT ENTER AT ALL. ") +
        $"Exit: stop floored at {tuning.MinStopPct ?? 0m:P2}, target {tuning.TargetRiskMultiple:F2}x " +
        "the stop, or the hold limit. Price is not read for the signal.";

    /// <inheritdoc />
    public StrategyRiskProfile? DescribeRisk(BotOptions opts)
    {
        // The narrowest stop this configuration can place, using the same floors as
        // VolatilityStops. Only a report: if the two disagree, the live geometry wins.
        var feeFloor = tuning.RoundTripFeeRate * VolatilityStops.MinStopAsFeeMultiple;
        var stopPct  = Math.Max(feeFloor, tuning.MinStopPct ?? 0m);

        if (tuning.MaxStopPct is { } cap && cap > 0m && stopPct > cap) stopPct = cap;
        if (stopPct <= 0m) return null;

        return new StrategyRiskProfile(
            Name, stopPct, stopPct * (decimal)tuning.TargetRiskMultiple,
            $"ATR geometry: stop floored at {stopPct:P2} (fee floor {feeFloor:P2}, noise " +
            $"floor {tuning.MinStopPct ?? 0m:P2}), target {tuning.TargetRiskMultiple:F2}x " +
            "the stop. A larger ATR widens both together, so the ratio holds.");
    }

    public async Task<EntryDecision> EvaluateEntryAsync(StrategyContext ctx, CancellationToken ct)
    {
        var opts = ctx.Options;

        try
        {
            var set = await flowRepo.GetRecentAsync(opts.Symbol, tuning.Signal.MinimumBars, ct);

            if (set.VenueCount == 0)
                return Refuse("NO_FLOW_BARS",
                    "flow_bars_15m has no closed buckets for this symbol. The aggregation " +
                    "worker has not run, or it has nothing to aggregate.");

            // A frozen table must stop entries rather than keep feeding stale data to them.
            var age = set.Age(DateTime.UtcNow);
            if (age > tuning.MaxBarAge)
                return Refuse("FLOW_BARS_STALE",
                    $"The newest closed bucket is {age.TotalMinutes:F0} min old, past the " +
                    $"{tuning.MaxBarAge.TotalMinutes:F0} min limit. Ingestion or aggregation has " +
                    "stopped; trading on this would be trading on the past.");

            var verdict = await ScoreLiveFirstAsync(opts.Symbol, set, ct);

            if (!verdict.Actionable)
            {
                LogAbstention(opts.Symbol, verdict.AbstainCode, verdict.Reason);

                // The verdict travels with the refusal so the caller can persist its numbers.
                return new EntryDecision(
                    false,
                    Rationale: $"{verdict.AbstainCode}: {verdict.Reason}",
                    Flow:      verdict);
            }

            var candles    = await flowRepo.GetRecentCandlesAsync(opts.Symbol, tuning.AtrLookbackMinutes, ct);
            var volatility = Volatility.Measure(candles, tuning.AtrBarMinutes);

            if (!volatility.IsUsable)
                return Refuse("NO_VOLATILITY_READ",
                    $"Only {candles.Count} candle(s) available, so the stop cannot be scaled to " +
                    "the market. Refusing rather than falling back to a fixed percentage.");

            var geometry = VolatilityStops.Resolve(
                entryPrice:         ctx.CurrentPrice,
                side:               verdict.Side!,
                volatility:         volatility,
                roundTripFeeRate:   tuning.RoundTripFeeRate,
                stopAtrMultiple:    tuning.StopAtrMultiple,
                targetRiskMultiple: tuning.TargetRiskMultiple,
                maxStopPct:         tuning.MaxStopPct,
                minStopPct:         tuning.MinStopPct);

            if (geometry.RewardRisk < tuning.MinRewardRisk)
                return Refuse("REWARD_RISK_TOO_LOW",
                    $"Stop {geometry.StopPct:P2} against target {geometry.TargetPct:P2} is " +
                    $"{geometry.RewardRisk:F2}:1 after fees, under the {tuning.MinRewardRisk:F2}:1 " +
                    $"minimum (ATR {volatility.AtrPct:F2}%).");

            log.LogInformation(
                "[XFlow] {Symbol} {Side} — stop {Stop:P2} target {Target:P2} ({Rr:F2}:1, ATR {Atr:F2}%)",
                opts.Symbol, verdict.Side, geometry.StopPct, geometry.TargetPct,
                geometry.RewardRisk, volatility.AtrPct);

            return new EntryDecision(
                Pass:       true,
                Side:       verdict.Side!,
                Rationale:  verdict.Reason,
                Composite:  (decimal)Math.Round(verdict.AggregateZ, 4),
                Geometry:   geometry,
                Flow:       verdict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refuse, never guess: without the evidence there is no reason to enter.
            log.LogError(ex, "[XFlow] Entry evaluation failed for {Symbol}; refusing.", opts.Symbol);
            return new EntryDecision(
                false,
                Rationale: $"EVALUATION_FAILED: {ex.Message}",
                Flow:      FlowVerdict.Abstain("EVALUATION_FAILED", ex.Message));
        }
    }

    /// <summary>
    /// Exit on the stop and target fixed when the position was opened. Levels are read from
    /// the trade, never recomputed: that would move the stop under a position already open.
    /// Both also rest on the exchange as an OCO, so they fire while the bot is down.
    /// </summary>
    public Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, CancellationToken ct)
    {
        var isLong = trade.Side != "SHORT";

        decimal stopPrice, targetPrice;

        if (trade.HasGeometry)
        {
            stopPrice   = trade.StopPrice!.Value;
            targetPrice = trade.TargetPrice!.Value;
        }
        else
        {
            // Not the stop this entry was sized against, so it is logged.
            log.LogWarning(
                "[XFlow] Trade {Id} has no stored stop or target; falling back to the configured " +
                "{Sl:P2}/{Tp:P2}. That is not the geometry this entry was sized against.",
                trade.Id, opts.StopLossPct, opts.TakeProfitPct);

            stopPrice   = isLong ? trade.EntryPrice * (1m - opts.StopLossPct)   : trade.EntryPrice * (1m + opts.StopLossPct);
            targetPrice = isLong ? trade.EntryPrice * (1m + opts.TakeProfitPct) : trade.EntryPrice * (1m - opts.TakeProfitPct);
        }

        // Stop before target when one reading clears both: the conservative resolution.
        if (isLong ? currentPrice <= stopPrice : currentPrice >= stopPrice)
            return Task.FromResult(new ExitDecision(true, "SL", currentPrice));

        if (isLong ? currentPrice >= targetPrice : currentPrice <= targetPrice)
            return Task.FromResult(new ExitDecision(true, "TP", currentPrice));

        return Task.FromResult(new ExitDecision(false, null, currentPrice));
    }

    /// <summary>
    /// Checks the rolling 15 minutes first, then the last settled bucket.
    ///
    /// Size is already true the moment the prints land, so waiting up to 18 minutes for a
    /// bucket to close and settle would let a trade open and close inside the very bucket
    /// whose volume should have triggered it.
    /// </summary>
    private async Task<FlowVerdict> ScoreLiveFirstAsync(string symbol, FlowBarSet set, CancellationToken ct)
    {
        var threshold = tuning.Signal.RatioHighVolumeUsd;

        if (threshold > 0m)
        {
            var live = await flowRepo.GetLiveBucketVolumeAsync(symbol, ct);

            if (live.TotalUsd >= threshold)
            {
                // With no dominant side, `ofi > 0 ? LONG : SHORT` would silently pick SHORT.
                if (live.Ofi == 0.0)
                    return FlowVerdict.Abstain(
                        "BUCKET_PERFECTLY_BALANCED",
                        "The rolling 15 minutes to now have traded " +
                        $"${live.TotalUsd / 1_000_000m:F2}M with buy and sell exactly equal, so " +
                        "there is no dominant side to enter with.",
                        0.0, 0.0, 0, set.ByVenue.Count, 0.0);

                var ratio = (1.0 + Math.Abs(live.Ofi)) / (1.0 - Math.Abs(live.Ofi));
                var side  = live.Ofi > 0 ? "LONG" : "SHORT";

                log.LogWarning(
                    "[XFlow] LIVE news print: {Vol:F2}M in the rolling 15 minutes to {Now:HH:mm:ss}, " +
                    "past the {Threshold:F1}M threshold. Entering {Side}.",
                    live.TotalUsd / 1_000_000m, DateTime.UtcNow, threshold / 1_000_000m, side);

                return new FlowVerdict(
                    Actionable:          true,
                    Side:                side,
                    AggregateOfi:        live.Ofi,
                    AggregateZ:          0.0,
                    AgreeingVenues:      0,
                    ParticipatingVenues: set.ByVenue.Count,
                    DispersionBps:       0.0,
                    AbstainCode:         "",
                    Reason:              "The rolling 15 minutes to now have traded " +
                                         $"${live.TotalUsd / 1_000_000m:F2}M, at or above the " +
                                         $"${threshold / 1_000_000m:F1}M news-print threshold. " +
                                         $"Entering WITH the heavier side at {ratio:F2}:1 " +
                                         $"{(live.Ofi > 0 ? "buy" : "sell")} " +
                                         $"(OFI {live.Ofi:+0.000;-0.000}). Read live off raw trades.",
                    EntryPath:           EntryPaths.HighVolume,
                    TriggerValue:        ratio);
            }
        }

        return CrossVenueFlowScorer.ScoreFlowRatio(set.ByVenue, DateTime.UtcNow, tuning.Signal);
    }

    private EntryDecision Refuse(string code, string message)
    {
        LogAbstention(null, code, message);

        // Carries a FlowVerdict so the code is persisted in its own column.
        return new EntryDecision(
            false,
            Rationale: $"{code}: {message}",
            Flow:      FlowVerdict.Abstain(code, message));
    }

    private string _lastAbstainCode = "";
    private int    _repeatCount;

    /// <summary>
    /// Cycles between restatements of an unchanged abstention: an hour at the default
    /// 30-second interval, so a long quiet spell still shows the bot is alive.
    /// </summary>
    private const int RestateEveryCycles = 120;

    /// <summary>
    /// Logs an abstention at Information when the reason changes and at Debug while it
    /// repeats, restating it every <see cref="RestateEveryCycles"/> cycles.
    /// </summary>
    private void LogAbstention(string? symbol, string code, string reason)
    {
        if (code == _lastAbstainCode)
        {
            _repeatCount++;

            if (_repeatCount % RestateEveryCycles == 0)
                log.LogInformation("[XFlow] still {Code} after {Count} cycles: {Reason}",
                    code, _repeatCount, reason);
            else
                log.LogDebug("[XFlow] still {Code} ({Count} cycles): {Reason}",
                    code, _repeatCount, reason);

            return;
        }

        if (_lastAbstainCode.Length > 0)
            log.LogInformation(
                "[XFlow] {Previous} held for {Count} cycle(s); now {Code}{Symbol}: {Reason}",
                _lastAbstainCode, _repeatCount + 1, code,
                symbol is null ? "" : $" on {symbol}", reason);
        else
            log.LogInformation("[XFlow] no entry — {Code}: {Reason}", code, reason);

        _lastAbstainCode = code;
        _repeatCount     = 0;
    }
}

/// <summary>Everything <see cref="CrossVenueFlowStrategy"/> can be tuned by.</summary>
public sealed class FlowStrategyOptions
{
    public const string Section = "FlowStrategy";

    /// <summary>
    /// Strategy name. Must match an entry in bot_config.active_strategies and is written to
    /// bot_trades.strategy.
    /// </summary>
    public string Name { get; set; } = CrossVenueFlowStrategy.StrategyName;

    public FlowSignalOptions Signal { get; set; } = new();

    /// <summary>
    /// Maximum age of the newest closed bucket. Past this, ingestion or aggregation has
    /// stopped rather than merely lagged.
    /// </summary>
    public TimeSpan MaxBarAge { get; set; } = TimeSpan.FromMinutes(35);

    /// <summary>Minutes of 1-minute candles the ATR is measured over.</summary>
    public int AtrLookbackMinutes { get; set; } = FlowGeometryDefaults.AtrLookbackMinutes;

    /// <summary>Bar size the true range is measured on, in minutes.</summary>
    public int AtrBarMinutes { get; set; } = FlowGeometryDefaults.AtrBarMinutes;

    public double StopAtrMultiple    { get; set; } = FlowGeometryDefaults.StopAtrMultiple;
    public double TargetRiskMultiple { get; set; } = FlowGeometryDefaults.TargetRiskMultiple;

    /// <summary>
    /// Round-trip cost assumed when placing the stop and target. The taker-both-legs figure,
    /// so uncertainty about maker/taker fills errs toward not trading.
    /// </summary>
    public decimal RoundTripFeeRate { get; set; } = TradingCosts.TakerRoundTrip;

    /// <summary>Refuse an entry whose reward:risk after fees is below this.</summary>
    public decimal MinRewardRisk { get; set; } = FlowGeometryDefaults.MinRewardRisk;

    /// <summary>
    /// Optional ceiling on the stop distance. Leave null: capping the stop puts it inside
    /// the market's own movement. Reduce position size instead.
    /// </summary>
    public decimal? MaxStopPct { get; set; } = null;

    /// <summary>Floor under the stop distance, as a fraction of entry. Null leaves only the fee floor.</summary>
    public decimal? MinStopPct { get; set; } = FlowGeometryDefaults.MinStopPct;
}
