using CryptoDecision.BotService.Bot;
using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Strategies;

/// <summary>
/// Entry on cross-venue order flow or a price dip, depending on <see cref="FlowEntryMode"/>;
/// exit on volatility-scaled levels fixed at entry.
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

    /// <summary>
    /// This instance's name, taken from its options block. Every per-strategy limit in
    /// TradingBotService keys off it, so two instances must never share a name.
    /// </summary>
    public string Name => tuning.Name;

    /// <inheritdoc />
    public string DescribeRule() => tuning.Signal.EntryMode switch
    {
        FlowEntryMode.FlowRatio =>
            (tuning.Signal.RatioHighVolumeUsd > 0m
                ? $"a closed 15m bucket, settled {tuning.Signal.RatioSettleMinutes} min, " +
                  $"trading >= ${tuning.Signal.RatioHighVolumeUsd / 1_000_000m:F1}M at ANY " +
                  "ratio -> enter WITH the heavier side (H11). There is no other entry: the " +
                  "ratio path is GONE, not disabled. Expect ~0.9 signals/day."
                : "RatioHighVolumeUsd is 0 and the ratio path was deleted, so THIS STRATEGY " +
                  "CANNOT ENTER AT ALL.") +
            " " + DescribeExitPolicy() +
            "PRICE IS NOT READ, so every price and z threshold is inert.",

        FlowEntryMode.CandleReversal =>
            DescribeExitPolicy() +
            $"LONG when price has fallen at least {tuning.Signal.ReversalDropPct:F2}% over " +
            $"{tuning.Signal.ReversalBars} closed 15m bar(s)" +
            ". PRICE ONLY for the signal — no order flow is read. signal_outcomes records " +
            "AggregateZ = 0 meaning 'not measured', not 'measured as nothing'. " +
            (tuning.Signal.MaxEntryVolumeUsd > 0m
                ? $"VETOED when the rolling 15 minutes have traded >= " +
                  $"${tuning.Signal.MaxEntryVolumeUsd / 1_000_000m:F1}M (H40): this rule buys " +
                  "falls in QUIET tape and loses in a flush, and the veto is the only thing " +
                  "here that reads volume at all."
                : "NO VOLUME CAP: MaxEntryVolumeUsd is 0, so a 0.60% fall is taken the same " +
                  "way in a dead hour and in a liquidation cascade (see H40)."),

        // An unrecognised mode says so instead of borrowing the nearest description.
        _ => $"UNRECOGNISED EntryMode '{tuning.Signal.EntryMode}'. Only FlowRatio and " +
             "CandleReversal have scorers in this build, and the evaluator will refuse " +
             "rather than score. Fix the config; do not trust anything below this line.",
    };

    /// <summary>States at startup which mechanisms can close a position early.</summary>
    private string DescribeExitPolicy() =>
        DescribeRatchet() +
        (!tuning.UseFlowOfiExit
            ? "EARLY EXIT OFF: only the stop, the target and the max-hold cap close a " +
              "position. "
            : $"EARLY EXIT: the {tuning.FlowOfiBars}-bucket OFI rule, every cycle. It " +
              "closes when aggregate buy/sell imbalance over those buckets turns against " +
              "the position. No model is consulted; there is none. ");

    private string DescribeRatchet() =>
        !tuning.UseRatchetExit
            ? "RATCHET: OFF (H42, 2026-10-16). Nothing closes a position on giveback from " +
              "its peak; the 3h max hold and the stop are what bound a position that turns. " +
              "It was worth +5.17R at a 12-hour hold and -4.98R at a 3-hour one. "
            : $"RATCHET: once a position reaches {tuning.RatchetArmR:F2}R of favourable " +
              $"excursion it is closed if it gives back {tuning.RatchetGivebackPct:P0} of that " +
              "peak, checked every cycle with no model call (H25). ";

    /// <summary>
    /// Where the target really sits once <c>use_dynamic_tp_sl</c> is on.
    ///
    /// The widening scales the barrier by <c>1 + 10 x excursion</c>, capped at 2, and the
    /// excursion is the trade's own peak, so the target retreats as price advances. They
    /// meet at <c>x = t / (1 - 10t)</c>; at or above t = 5% the cap binds and the target
    /// is simply 2t.
    /// </summary>
    internal static decimal EffectiveTargetPct(decimal storedTargetPct, bool dynamicOn)
    {
        if (!dynamicOn || storedTargetPct <= 0m) return storedTargetPct;

        // The two branches agree exactly at t = 5%, so this is continuous.
        return storedTargetPct < 0.05m
            ? storedTargetPct / (1m - 10m * storedTargetPct)
            : storedTargetPct * 2m;
    }

    /// <inheritdoc />
    public StrategyRiskProfile? DescribeRisk(BotOptions opts)
    {
        // The narrowest stop this configuration can place, using the same floors as
        // VolatilityStops. Only a report: if the two disagree, the live geometry wins.
        var feeFloor = tuning.RoundTripFeeRate * VolatilityStops.MinStopAsFeeMultiple;
        var stopPct  = Math.Max(feeFloor, tuning.MinStopPct ?? 0m);

        if (tuning.MaxStopPct is { } cap && cap > 0m && stopPct > cap) stopPct = cap;
        if (stopPct <= 0m) return null;

        // The stop is reported at its stored width: the dynamic widening only applies
        // once a trade is in profit, so it cannot be stated up front.
        var dyn = opts.UseDynamicTpSl;

        var stored    = stopPct * (decimal)tuning.TargetRiskMultiple;
        var effective = EffectiveTargetPct(stored, dyn);

        return new StrategyRiskProfile(
            Name, stopPct, effective,
            $"ATR geometry: stop floored at {stopPct:P2} (fee floor {feeFloor:P2}, noise " +
            $"floor {tuning.MinStopPct ?? 0m:P2}), target {tuning.TargetRiskMultiple:F2}x " +
            "the stop. A larger ATR widens both together, so the ratio holds." +
            (dyn
                ? $" use_dynamic_tp_sl is ON, so the {stored:P2} target RETREATS as price " +
                  $"advances and is only reachable at {effective:P2}; the stop may widen to " +
                  "2x the same way, measured at 1.04x when stops actually fired."
                : ""));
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

            var candles = await flowRepo.GetRecentCandlesAsync(
                opts.Symbol, tuning.AtrLookbackMinutes, ct);

            var verdict = tuning.Signal.EntryMode switch
            {
                FlowEntryMode.CandleReversal =>
                    CrossVenueFlowScorer.ScoreReversal(candles, DateTime.UtcNow, tuning.Signal),

                FlowEntryMode.FlowRatio =>
                    await ScoreFlowRatioLiveFirstAsync(opts.Symbol, set, ct),

                // Never fall through to another rule's scorer.
                _ => FlowVerdict.Abstain(
                    "UNRECOGNISED_ENTRY_MODE",
                    $"EntryMode '{tuning.Signal.EntryMode}' has no scorer in this build. " +
                    "FlowRatio and CandleReversal are the only rules that exist; fix the " +
                    "config rather than trusting anything downstream of this."),
            };

            // Tape vetoes for the dip rule. Applied here rather than in the scorer because
            // they need a database read; they veto an actionable verdict without changing
            // the signal, so "fired and vetoed" stays distinct from "never fired".
            if (verdict.Actionable
                && tuning.Signal.EntryMode == FlowEntryMode.CandleReversal
                && tuning.Signal.MaxEntryVolumeUsd > 0m)
            {
                var tape = await flowRepo.GetLiveBucketVolumeAsync(opts.Symbol, ct);

                if (tuning.Signal.MinAvgTradeUsd > 0m
                    && tape.TradeCount > 0
                    && tape.AvgTradeUsd < tuning.Signal.MinAvgTradeUsd)
                {
                    verdict = FlowVerdict.Abstain(
                        "TAPE_TOO_FINE",
                        $"The rolling 15 minutes traded ${tape.TotalUsd / 1_000_000m:F2}M across " +
                        $"{tape.TradeCount:N0} fills, a mean of ${tape.AvgTradeUsd:F0} against the " +
                        $"${tuning.Signal.MinAvgTradeUsd:F0} floor. The price signal fired and is " +
                        "unchanged; what is refused is taking it into a tape cut this fine. " +
                        "Measured worst-in-both-halves on 8,853 windows, and 3 of 4 stop-outs.",
                        verdict.AggregateOfi, verdict.AggregateZ, verdict.AgreeingVenues,
                        verdict.ParticipatingVenues, verdict.DispersionBps);
                }
                else if (tape.TotalUsd >= tuning.Signal.MaxEntryVolumeUsd)
                {
                    verdict = FlowVerdict.Abstain(
                        "TAPE_TOO_HEAVY",
                        $"The rolling 15 minutes have traded ${tape.TotalUsd / 1_000_000m:F2}M, " +
                        $"at or above the ${tuning.Signal.MaxEntryVolumeUsd / 1_000_000m:F1}M cap " +
                        "this rule will not buy a fall into. The price signal fired and is " +
                        "unchanged; what is refused is taking it in a flush, where the same " +
                        "0.60% drop stops being a dip and starts being the start of a move " +
                        "(H40). Quiet tape is where this rule earns.",
                        verdict.AggregateOfi, verdict.AggregateZ, verdict.AgreeingVenues,
                        verdict.ParticipatingVenues, verdict.DispersionBps);
                }
            }

            if (!verdict.Actionable)
            {
                LogAbstention(opts.Symbol, verdict.AbstainCode, verdict.Reason);

                // The verdict travels with the refusal so the caller can persist its numbers.
                return new EntryDecision(
                    false,
                    Rationale: $"{verdict.AbstainCode}: {verdict.Reason}",
                    Flow:      verdict);
            }

            var volatility = Volatility.Measure(candles, tuning.AtrBarMinutes);

            if (!volatility.IsUsable)
                return Refuse("NO_VOLATILITY_READ",
                    $"Only {candles.Count} candle(s) available, so the stop cannot be scaled to " +
                    "the market. Refusing rather than falling back to a fixed percentage — a stop " +
                    "of the wrong width is what this strategy exists to stop doing.");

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
                "[XFlow] {Symbol} {Side} — z={Z:F2}, {Agree}/{Part} venues, dispersion {Disp:F1}bps, " +
                "stop {Stop:P2} target {Target:P2} ({Rr:F2}:1, ATR {Atr:F2}%)",
                opts.Symbol, verdict.Side, verdict.AggregateZ, verdict.AgreeingVenues,
                verdict.ParticipatingVenues, verdict.DispersionBps,
                geometry.StopPct, geometry.TargetPct, geometry.RewardRisk, volatility.AtrPct);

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
                log.LogInformation(
                    "[XFlow] still {Code} after {Count} cycles: {Reason}",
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

    /// <summary>
    /// Exit on the stop and target fixed when the position was opened.
    ///
    /// Levels are read from the trade, never recomputed from a fresh volatility reading or
    /// from bot_config: either would move the stop under a position already open.
    /// </summary>
    public async Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, CancellationToken ct)
    {
        var rawChange = (currentPrice - trade.EntryPrice) / trade.EntryPrice;
        var changePct = trade.Side == "SHORT" ? -rawChange : rawChange;

        // A trade without stored geometry falls back to the configured percentages, which
        // is not the stop it was sized against, so it is logged.
        if (!trade.HasGeometry)
        {
            log.LogWarning(
                "[XFlow] Trade {Id} has no stored stop or target; falling back to the configured " +
                "{Sl:P2}/{Tp:P2}. That is not the geometry this entry was sized against.",
                trade.Id, opts.StopLossPct, opts.TakeProfitPct);

            if (changePct >= opts.TakeProfitPct) return Exit("TP", currentPrice, changePct);
            if (changePct <= -opts.StopLossPct)  return Exit("SL", currentPrice, changePct);
            return new ExitDecision(false, null, currentPrice, changePct);
        }

        var isLong    = trade.Side != "SHORT";
        var stopPrice = trade.StopPrice!.Value;
        var tgtPrice  = trade.TargetPrice!.Value;

        // Reported on the decision for the caller to persist; never read back here.
        decimal? dynamicStop = null, dynamicTarget = null;

        // Dynamic widening: both barriers scale outward with the trade's favourable
        // excursion, capped at 2x. Widening the stop raises the loss a position can take
        // beyond what it was sized for.
        //
        // The scaled levels are recomputed from the STORED ones every cycle and must never
        // be written back to target_price/stop_price: the scale reads its own input, so
        // writing it back compounds every cycle until the position effectively has no stop.
        if (opts.UseDynamicTpSl && trade.PeakPrice.HasValue)
        {
            var excursion = isLong
                ? (trade.PeakPrice.Value - trade.EntryPrice) / trade.EntryPrice
                : (trade.EntryPrice - trade.PeakPrice.Value) / trade.EntryPrice;

            // Only favourable travel widens anything.
            if (excursion > 0m)
            {
                var scale = Math.Clamp(1m + excursion * 10m, 1m, 2m);

                var stopDist = Math.Abs(trade.EntryPrice - stopPrice) * scale;
                var tgtDist  = Math.Abs(tgtPrice - trade.EntryPrice) * scale;

                stopPrice = isLong ? trade.EntryPrice - stopDist : trade.EntryPrice + stopDist;
                tgtPrice  = isLong ? trade.EntryPrice + tgtDist  : trade.EntryPrice - tgtDist;

                dynamicStop   = stopPrice;
                dynamicTarget = tgtPrice;

                if (scale > 1.01m)
                    log.LogInformation(
                        "[XFlow] Trade {Id} dynamic scale {Scale:F2}x on {Exc:P2} excursion: " +
                        "stop {Stop:F4}, target {Target:F4} (stored target was {Stored:F4}). " +
                        "Risk now up to {Risk:F2}x what this position was sized for.",
                        trade.Id, scale, excursion, stopPrice, tgtPrice,
                        trade.TargetPrice!.Value, scale);
            }
        }

        // Stop before target when one reading clears both: the conservative resolution.
        var hitStop = isLong ? currentPrice <= stopPrice : currentPrice >= stopPrice;
        if (hitStop) return Exit("SL", currentPrice, changePct, dynamicStop, dynamicTarget);

        var hitTarget = isLong ? currentPrice >= tgtPrice : currentPrice <= tgtPrice;
        if (hitTarget) return Exit("TP", currentPrice, changePct, dynamicStop, dynamicTarget);

        // Ratchet: close a position that gives back RatchetGivebackPct of its peak
        // excursion once that peak has reached RatchetArmR.
        if (tuning.UseRatchetExit && trade.PeakPrice.HasValue)
        {
            // R is measured against the STORED stop, the distance the position was sized
            // on. The widened stop would make the arm threshold drift as the trade travels.
            var riskDist = Math.Abs(trade.EntryPrice - trade.StopPrice!.Value);

            if (riskDist > 0m)
            {
                var peakR = (isLong
                    ? trade.PeakPrice.Value - trade.EntryPrice
                    : trade.EntryPrice - trade.PeakPrice.Value) / riskDist;

                var nowR = (isLong
                    ? currentPrice - trade.EntryPrice
                    : trade.EntryPrice - currentPrice) / riskDist;

                if (peakR >= tuning.RatchetArmR)
                {
                    var floorR = peakR * (1m - tuning.RatchetGivebackPct);

                    if (nowR <= floorR)
                    {
                        log.LogInformation(
                            "[XFlow] Trade {Id} {Side} RATCHET exit at {Now:F3}R: peak was " +
                            "{Peak:F3}R, floor {Floor:F3}R ({Give:P0} giveback, armed at {Arm:F2}R). " +
                            "Entry {Entry:F4}, peak {PeakPx:F4}, now {Price:F4}.",
                            trade.Id, trade.Side, nowR, peakR, floorR,
                            tuning.RatchetGivebackPct, tuning.RatchetArmR,
                            trade.EntryPrice, trade.PeakPrice.Value, currentPrice);

                        return Exit("RATCHET", currentPrice, changePct, dynamicStop, dynamicTarget);
                    }
                }
            }
        }

        // OFI exit: close when the aggregate imbalance over the last FlowOfiBars closed
        // buckets turns against the position.
        if (!tuning.UseFlowOfiExit)
            return new ExitDecision(false, null, currentPrice, changePct, dynamicStop, dynamicTarget);

        var reversal = await OfiTurnedAgainstAsync(trade, ct);

        if (reversal is not null)
        {
            log.LogInformation(
                "[XFlow] Trade {Id} {Side} closing on OFI reversal at {Change:P2}: {Why}",
                trade.Id, trade.Side, changePct, reversal);

            return Exit("OFI_REVERSAL", currentPrice, changePct, dynamicStop, dynamicTarget);
        }

        return new ExitDecision(false, null, currentPrice, changePct, dynamicStop, dynamicTarget);
    }

    /// <summary>
    /// Has the aggregate imbalance over the last <see cref="FlowStrategyOptions.FlowOfiBars"/>
    /// closed buckets turned against this position, after having been with it?
    ///
    /// The "after having been with it" condition stops a window that mostly predates the
    /// entry from closing the trade on its first bucket. Stateless: every cycle re-reads
    /// the buckets since entry. Returns a sentence, or null when the answer is no or
    /// unknown — not knowing never closes a position its stop already protects.
    /// </summary>
    private async Task<string?> OfiTurnedAgainstAsync(BotTrade trade, CancellationToken ct)
    {
        var bars = Math.Max(1, tuning.FlowOfiBars);

        try
        {
            // One bucket per elapsed quarter hour, plus the window, plus slack for the
            // bucket still filling. Capped so a stuck position cannot ask for an unbounded read.
            var elapsed = DateTime.UtcNow - trade.OpenedAt;
            var since   = (int)Math.Ceiling(Math.Max(0, elapsed.TotalMinutes) / 15.0);
            var needed  = Math.Min(since + bars + 2, 96);

            var set = await flowRepo.GetRecentAsync(trade.Symbol, needed, ct);
            if (set.VenueCount == 0) return null;

            var age = set.Age(DateTime.UtcNow);
            if (age > tuning.MaxBarAge)
            {
                log.LogWarning(
                    "[XFlow] OFI exit skipped for trade {Id}: newest bucket is {Age:F0} min old, " +
                    "past the {Limit:F0} min limit. Holding; the stop still applies.",
                    trade.Id, age.TotalMinutes, tuning.MaxBarAge.TotalMinutes);
                return null;
            }

            var closed = CrossVenueFlowScorer.OfiByClosedBucket(set.ByVenue, DateTime.UtcNow, needed);
            if (closed.Count < bars) return null;

            // ofi = (b-s)/(b+s)  =>  b = v(1+ofi)/2,  s = v(1-ofi)/2
            var buy  = closed.Select(x => x.VolumeUsd * (1m + (decimal)x.Ofi) / 2m).ToArray();
            var sell = closed.Select(x => x.VolumeUsd * (1m - (decimal)x.Ofi) / 2m).ToArray();

            var isLong = trade.Side != "SHORT";
            bool wasFavourable = false;
            double latestOfi = 0.0;
            DateTime latestBucket = default;
            decimal windowVol = 0m;

            for (var i = bars - 1; i < closed.Count; i++)
            {
                // Only readings whose bucket closed after the position opened count.
                if (closed[i].Bucket.AddMinutes(15) <= trade.OpenedAt) continue;

                decimal b = 0m, s = 0m;
                for (var j = i - bars + 1; j <= i; j++) { b += buy[j]; s += sell[j]; }

                var total = b + s;
                if (total <= 0m) continue;

                var ofi = (double)((b - s) / total);
                var withTrade = isLong ? ofi > 0.0 : ofi < 0.0;

                if (withTrade) wasFavourable = true;
                else if (wasFavourable)
                {
                    latestOfi    = ofi;
                    latestBucket = closed[i].Bucket;
                    windowVol    = total;

                    return $"{bars}-bucket imbalance turned {(isLong ? "sell" : "buy")}-side at " +
                           $"{latestBucket:HH:mm} — OFI {latestOfi:+0.000;-0.000} on " +
                           $"${windowVol / 1_000_000m:F1}M over {bars * 15} minutes, after having " +
                           $"favoured this {trade.Side} earlier in the hold.";
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed read never closes a position; the stop does not depend on it.
            log.LogError(ex, "[XFlow] OFI exit check failed for trade {Id}; holding.", trade.Id);
            return null;
        }
    }

    /// <summary>
    /// Checks the bucket in progress first, then falls back to the settled one.
    ///
    /// Size is already true the moment the prints land, so waiting up to 18 minutes for a
    /// bucket to close and settle would let a trade open and close inside the very bucket
    /// whose volume should have stopped it. Re-entry on the same spike is bounded by the
    /// existing caps (max_open_high_volume, max_open_per_side, cooldown_seconds).
    /// </summary>
    private async Task<FlowVerdict> ScoreFlowRatioLiveFirstAsync(
        string symbol, FlowBarSet set, CancellationToken ct)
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

                log.LogWarning(
                    "[XFlow] LIVE news print: {Vol:F2}M in the rolling 15 minutes to {Now:HH:mm:ss}, " +
                    "past the {Threshold:F1}M threshold. Entering {Side} now rather than waiting " +
                    "for a bucket to close and settle, which costs up to 18 minutes.",
                    live.TotalUsd / 1_000_000m, DateTime.UtcNow,
                    threshold / 1_000_000m, live.Ofi > 0 ? "LONG" : "SHORT");

                return new FlowVerdict(
                    Actionable:          true,
                    Side:                live.Ofi > 0 ? "LONG" : "SHORT",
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
                                         $"(OFI {live.Ofi:+0.000;-0.000}) — a lead of " +
                                         $"{Math.Abs(live.Ofi) * 100:F1}% of the notional so far. " +
                                         "Read LIVE off raw trades, not a settled bucket. Volume " +
                                         "is the whole signal here; price is not consulted.",
                    EntryPath:           EntryPaths.HighVolume,
                    TriggerValue:        ratio);
            }
        }

        return CrossVenueFlowScorer.ScoreFlowRatio(set.ByVenue, DateTime.UtcNow, tuning.Signal);
    }

    private static ExitDecision Exit(
        string reason, decimal price, decimal changePct,
        decimal? dynamicStop = null, decimal? dynamicTarget = null) =>
        new(true, reason, price, changePct, dynamicStop, dynamicTarget);
}

/// <summary>
/// Everything <see cref="CrossVenueFlowStrategy"/> can be tuned by. One options block is
/// one strategy instance.
/// </summary>
public sealed class FlowStrategyOptions
{
    public const string Section = "FlowStrategy";

    /// <summary>Configuration section for the dip-rule instance.</summary>
    public const string DipSection = "DipStrategy";

    /// <summary>
    /// Strategy name. Must match an entry in bot_config.active_strategies and is written to
    /// bot_trades.strategy. Every per-strategy limit keys off it, so it must be unique.
    /// </summary>
    public string Name { get; set; } = CrossVenueFlowStrategy.StrategyName;

    public FlowSignalOptions Signal { get; set; } = new();

    /// <summary>
    /// Maximum age of the newest closed bucket. Past this, ingestion or aggregation has
    /// stopped rather than merely lagged.
    /// </summary>
    public TimeSpan MaxBarAge { get; set; } = TimeSpan.FromMinutes(35);

    /// <summary>Minutes of 1-minute candles to load. 1440 = 24 hours.</summary>
    public int AtrLookbackMinutes { get; set; } = FlowGeometryDefaults.AtrLookbackMinutes;

    /// <summary>
    /// Bar size the true range is measured on, in minutes. Must be comparable to the
    /// holding period, not the polling interval.
    /// </summary>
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

    /// <summary>
    /// Floor under the stop distance, as a fraction of entry. Null leaves only the fee floor.
    /// </summary>
    public decimal? MinStopPct { get; set; } = FlowGeometryDefaults.MinStopPct;

    /// <summary>
    /// Close a position when the imbalance over the last <see cref="FlowOfiBars"/> closed
    /// buckets turns against it, after having favoured it earlier in the hold.
    /// </summary>
    public bool UseFlowOfiExit { get; set; } = true;

    /// <summary>Closed 15-minute buckets summed for the OFI exit. 10 = 150 minutes.</summary>
    public int FlowOfiBars { get; set; } = 10;

    /// <summary>Close a position that has given back too much of its best excursion.</summary>
    public bool UseRatchetExit { get; set; } = true;

    /// <summary>Favourable excursion, in R against the stored stop, before the ratchet arms.</summary>
    public decimal RatchetArmR { get; set; } = 0.25m;

    /// <summary>Fraction of the peak the position may give back before it is closed.</summary>
    public decimal RatchetGivebackPct { get; set; } = 0.40m;
}
