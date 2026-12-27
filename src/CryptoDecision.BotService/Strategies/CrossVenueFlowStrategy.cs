using CryptoDecision.BotService.Bot;
using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Strategies;

/// <summary>
/// HV: when the trade rate surges (see <see cref="FlowSignalOptions"/>), enter with the side
/// that traded more often. Exits at the stop and target fixed at entry, or at the hold limit.
/// </summary>
public sealed class CrossVenueFlowStrategy(
    IFlowBarRepository              flowRepo,
    FlowStrategyOptions             tuning,
    ILogger<CrossVenueFlowStrategy> log) : ITradingStrategy
{
    public const string StrategyName = "XVENUE_FLOW";

    public string Name => tuning.Name;

    public string DescribeRule()
    {
        var s = tuning.Signal;
        var trigger = s.TradeCountSurgeMultiple > 0
            ? $"{s.CountWindowMinutes} min trades >= {s.TradeCountSurgeMultiple:F1}x normal with 15 min volume >= " +
              $"${s.MinVolumeUsd / 1_000_000m:F1}M" +
              (s.MaxPerpSpotRatio > 0 ? $", spot-led (Binance perp/spot < {s.MaxPerpSpotRatio:F1})" : "") +
              " -> enter with the side with more trades"
            : "TRIGGER OFF (TradeCountSurgeMultiple = 0): this strategy cannot enter";
        return $"{trigger}. Exit: stop >= {tuning.MinStopPct ?? 0m:P2}, target {tuning.TargetRiskMultiple:F2}x " +
               "the stop, or the hold limit.";
    }

    public StrategyRiskProfile? DescribeRisk()
    {
        // Narrowest stop this configuration can place; the live geometry may be wider.
        var feeFloor = tuning.RoundTripFeeRate * VolatilityStops.MinStopAsFeeMultiple;
        var stopPct  = Math.Max(feeFloor, tuning.MinStopPct ?? 0m);

        if (tuning.MaxStopPct is { } cap && cap > 0m && stopPct > cap) stopPct = cap;
        if (stopPct <= 0m) return null;

        return new StrategyRiskProfile(
            stopPct, stopPct * (decimal)tuning.TargetRiskMultiple,
            $"Stop floored at {stopPct:P2}, target {tuning.TargetRiskMultiple:F2}x the stop.");
    }

    public async Task<EntryDecision> EvaluateEntryAsync(StrategyContext ctx, CancellationToken ct)
    {
        var opts = ctx.Options;

        try
        {
            var coverage = await flowRepo.GetCoverageAsync(opts.Symbol, ct);

            if (coverage.VenueCount == 0)
                return Refuse("NO_FLOW_BARS", "flow_bars_15m has no closed buckets for this symbol.");

            var age = coverage.Age(DateTime.UtcNow);
            if (age > tuning.MaxBarAge)
                return Refuse("FLOW_BARS_STALE",
                    $"Newest bucket is {age.TotalMinutes:F0} min old (limit {tuning.MaxBarAge.TotalMinutes:F0}); " +
                    "ingestion or aggregation has stopped.");

            var verdict = await ScoreAsync(opts.Symbol, coverage.VenueCount, ct);

            if (!verdict.Actionable)
            {
                LogAbstention(opts.Symbol, verdict.AbstainCode, verdict.Reason);

                // The would-be stop and target, so a filtered signal can be labelled like a real one.
                var wouldBe = verdict.IsFilteredSignal
                    ? await ResolveGeometryAsync(opts.Symbol, verdict.Side!, ctx.CurrentPrice, ct)
                    : null;

                return new EntryDecision(false, Rationale: $"{verdict.AbstainCode}: {verdict.Reason}",
                    Geometry: wouldBe, Flow: verdict);
            }

            if (await ResolveGeometryAsync(opts.Symbol, verdict.Side!, ctx.CurrentPrice, ct) is not { } geometry)
                return Refuse("NO_VOLATILITY_READ", "Too few recent candles; cannot size the stop.");

            if (geometry.RewardRisk < tuning.MinRewardRisk)
                return Refuse("REWARD_RISK_TOO_LOW",
                    $"Stop {geometry.StopPct:P2} vs target {geometry.TargetPct:P2} is {geometry.RewardRisk:F2}:1 " +
                    $"after fees, under {tuning.MinRewardRisk:F2}:1.");

            log.LogInformation("[XFlow] {Symbol} {Side} — stop {Stop:P2} target {Target:P2} ({Rr:F2}:1, ATR {Atr:F2}%)",
                opts.Symbol, verdict.Side, geometry.StopPct, geometry.TargetPct, geometry.RewardRisk, geometry.AtrPctUsed);

            return new EntryDecision(true, verdict.Side!, verdict.Reason, Geometry: geometry, Flow: verdict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "[XFlow] Entry evaluation failed for {Symbol}; refusing.", opts.Symbol);
            return new EntryDecision(false, Rationale: $"EVALUATION_FAILED: {ex.Message}",
                Flow: FlowVerdict.Abstain("EVALUATION_FAILED", ex.Message));
        }
    }

    /// <summary>Stop and target from recent volatility; null when there are too few candles.</summary>
    private async Task<StopGeometry?> ResolveGeometryAsync(
        string symbol, string side, decimal price, CancellationToken ct)
    {
        var candles    = await flowRepo.GetRecentCandlesAsync(symbol, tuning.AtrLookbackMinutes, ct);
        var volatility = Volatility.Measure(candles, tuning.AtrBarMinutes);

        return volatility.IsUsable
            ? VolatilityStops.Resolve(
                entryPrice:         price,
                side:               side,
                volatility:         volatility,
                roundTripFeeRate:   tuning.RoundTripFeeRate,
                stopAtrMultiple:    tuning.StopAtrMultiple,
                targetRiskMultiple: tuning.TargetRiskMultiple,
                maxStopPct:         tuning.MaxStopPct,
                minStopPct:         tuning.MinStopPct)
            : null;
    }

    /// <summary>Exit at the stop or target stored on the trade; both also rest on the exchange.</summary>
    public ExitDecision EvaluateExit(BotTrade trade, decimal currentPrice, BotOptions opts)
    {
        var isLong = trade.Side != "SHORT";
        decimal stop, target;

        if (trade.HasGeometry)
        {
            stop   = trade.StopPrice!.Value;
            target = trade.TargetPrice!.Value;
        }
        else
        {
            log.LogWarning("[XFlow] Trade {Id} has no stored stop/target; using bot_config {Sl:P2}/{Tp:P2}.",
                trade.Id, opts.StopLossPct, opts.TakeProfitPct);
            stop   = trade.EntryPrice * (isLong ? 1m - opts.StopLossPct   : 1m + opts.StopLossPct);
            target = trade.EntryPrice * (isLong ? 1m + opts.TakeProfitPct : 1m - opts.TakeProfitPct);
        }

        // Stop first when one reading clears both.
        if (isLong ? currentPrice <= stop : currentPrice >= stop)
            return new ExitDecision(true, "SL");
        if (isLong ? currentPrice >= target : currentPrice <= target)
            return new ExitDecision(true, "TP");
        return new ExitDecision(false, null);
    }

    /// <summary>Read live off raw trades every cycle: a closed bucket arrives after the move has started.</summary>
    private async Task<FlowVerdict> ScoreAsync(string symbol, int venueCount, CancellationToken ct)
    {
        var s = tuning.Signal;
        if (s.TradeCountSurgeMultiple <= 0)
            return FlowVerdict.Abstain("TRIGGER_OFF", "TradeCountSurgeMultiple is 0.", 0.0, venueCount);

        if (await TradeCountBaselineAsync(symbol, ct) is not { } baseline)
            return FlowVerdict.Abstain("NO_COUNT_BASELINE",
                "Not enough flow_bars_15m history for a 7-day trade-rate baseline.", 0.0, venueCount);

        var live     = await flowRepo.GetLiveFlowAsync(symbol, s.CountWindowMinutes, s.TriggerVenues, ct);
        var multiple = live.TotalCount / (baseline * s.CountWindowMinutes / 15.0);
        var ofi      = live.TotalCount > 0 ? (double)(live.BuyCount - live.SellCount) / live.TotalCount : 0.0;
        var volume   = $"${live.TotalUsd / 1_000_000m:F2}M";

        if (multiple < s.TradeCountSurgeMultiple || live.TotalUsd < s.MinVolumeUsd)
            return FlowVerdict.Abstain("BELOW_TRIGGER",
                $"Trades in the last {s.CountWindowMinutes} min are {multiple:F1}x normal (trigger " +
                $"{s.TradeCountSurgeMultiple:F1}x); 15 min volume {volume} (floor ${s.MinVolumeUsd / 1_000_000m:F1}M).",
                ofi, venueCount);

        if (live.BuyCount == live.SellCount)
            return FlowVerdict.Abstain("COUNT_PERFECTLY_BALANCED",
                $"Trades at {multiple:F1}x normal with buys and sells equal.", ofi, venueCount);

        // Spot-led only: a surge carried by perp volume is leverage and did not follow through.
        var side  = ofi > 0 ? "LONG" : "SHORT";
        var ratio = live.PerpSpotRatio;
        if (s.MaxPerpSpotRatio > 0)
        {
            if (ratio is null)
                return FlowVerdict.Filtered("NO_PERP_DATA", side, ofi, venueCount, EntryPaths.TradeCount, multiple, ratio,
                    $"Trades at {multiple:F1}x normal, but there is no Binance perp or spot volume in the last " +
                    "15 min, so the spot-led check cannot run. Is the BinancePerp feed up?");

            if (ratio >= s.MaxPerpSpotRatio)
                return FlowVerdict.Filtered("PERP_LED", side, ofi, venueCount, EntryPaths.TradeCount, multiple, ratio,
                    $"Trades at {multiple:F1}x normal, but Binance perp traded {ratio:F1}x spot in 15 min " +
                    $"(limit {s.MaxPerpSpotRatio:F1}x): a leverage-led surge, skipped.");
        }

        log.LogWarning("[XFlow] Trade surge: {Multiple:F1}x normal in {Window} min, {Volume} in 15 min, perp/spot {Ratio:F1}. Entering {Side}.",
            multiple, s.CountWindowMinutes, volume, ratio, side);

        return FlowVerdict.Enter(side, ofi, venueCount, EntryPaths.TradeCount, multiple, ratio,
            $"Trades in the last {s.CountWindowMinutes} min are {multiple:F1}x normal (trigger " +
            $"{s.TradeCountSurgeMultiple:F1}x) with {volume} traded in 15 min, spot-led (Binance perp/spot " +
            $"{ratio:F1}x). Entering with the side with more trades: {live.BuyCount:N0} buys vs {live.SellCount:N0} sells.");
    }

    private double?  _countBaseline;
    private DateTime _countBaselineAt;

    /// <summary>7-day median trades per bucket, re-read once per bucket.</summary>
    private async Task<double?> TradeCountBaselineAsync(string symbol, CancellationToken ct)
    {
        if (DateTime.UtcNow - _countBaselineAt > TimeSpan.FromMinutes(15))
        {
            try { _countBaseline = await flowRepo.GetTradeCountBaselineAsync(symbol, tuning.Signal.TriggerVenues, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "[XFlow] Trade-count baseline unreadable; count trigger skipped.");
                _countBaseline = null;
            }
            _countBaselineAt = DateTime.UtcNow;
        }
        return _countBaseline is > 0 ? _countBaseline : null;
    }

    private EntryDecision Refuse(string code, string message)
    {
        LogAbstention(null, code, message);
        return new EntryDecision(false, Rationale: $"{code}: {message}", Flow: FlowVerdict.Abstain(code, message));
    }

    private string _lastAbstainCode = "";
    private int    _repeatCount;

    /// <summary>Restate an unchanged abstention every hour at the 30 s cycle.</summary>
    private const int RestateEveryCycles = 120;

    /// <summary>Log an abstention when its code changes; while it repeats, only every hour.</summary>
    private void LogAbstention(string? symbol, string code, string reason)
    {
        if (code == _lastAbstainCode)
        {
            if (++_repeatCount % RestateEveryCycles == 0)
                log.LogInformation("[XFlow] still {Code} after {Count} cycles: {Reason}", code, _repeatCount, reason);
            return;
        }

        log.LogInformation("[XFlow] no entry — {Code}{Symbol}: {Reason}", code, symbol is null ? "" : $" on {symbol}", reason);
        _lastAbstainCode = code;
        _repeatCount     = 0;
    }
}

public sealed class FlowStrategyOptions
{
    public const string Section = "FlowStrategy";

    /// <summary>Must match bot_config.active_strategies; written to bot_trades.strategy.</summary>
    public string Name { get; set; } = CrossVenueFlowStrategy.StrategyName;

    public FlowSignalOptions Signal { get; set; } = new();

    /// <summary>Newest closed bucket older than this means ingestion or aggregation stopped.</summary>
    public TimeSpan MaxBarAge { get; set; } = TimeSpan.FromMinutes(35);

    public int    AtrLookbackMinutes { get; set; } = FlowGeometryDefaults.AtrLookbackMinutes;
    public int    AtrBarMinutes      { get; set; } = FlowGeometryDefaults.AtrBarMinutes;
    public double StopAtrMultiple    { get; set; } = FlowGeometryDefaults.StopAtrMultiple;
    public double TargetRiskMultiple { get; set; } = FlowGeometryDefaults.TargetRiskMultiple;

    /// <summary>Round trip assumed when placing stop and target: taker both legs.</summary>
    public decimal RoundTripFeeRate { get; set; } = TradingCosts.TakerRoundTrip;

    public decimal MinRewardRisk { get; set; } = FlowGeometryDefaults.MinRewardRisk;

    /// <summary>Optional cap on the stop distance. Leave null; shrink the size instead.</summary>
    public decimal? MaxStopPct { get; set; } = null;

    /// <summary>Floor under the stop distance, as a fraction of entry.</summary>
    public decimal? MinStopPct { get; set; } = FlowGeometryDefaults.MinStopPct;
}
