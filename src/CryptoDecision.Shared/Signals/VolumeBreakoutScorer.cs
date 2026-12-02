namespace CryptoDecision.Shared.Signals;

/// <summary>One closed or in-progress 15-minute futures bar, oldest first.</summary>
public sealed record KlineBar(DateTime OpenTime, decimal High, decimal Low, decimal Close, decimal QuoteVolume);

/// <summary>Thresholds for <see cref="VolumeBreakoutScorer"/>.</summary>
/// <param name="SpikeSigma">
/// How far the bar's log quote volume must sit above the baseline mean, in standard
/// deviations. 3.0 and 4.0 were also positive in the backtest; 3.5 is the value fixed
/// before the robustness checks.
/// </param>
/// <param name="BaselineBars">Bars before the signal bar that form the volume baseline. 672 = 7 days.</param>
/// <param name="TrendBars">Bars back the trend is measured over. 1344 = 14 days.</param>
public sealed record VolumeBreakoutSignal(
    double SpikeSigma   = 3.5,
    int    BaselineBars = 672,
    int    TrendBars    = 1344);

/// <summary>
/// Long when the last closed 15-minute bar is an up bar on extreme volume while the 14-day
/// trend is up. Pure function: no state, no clock, no I/O.
///
/// Each condition was needed in the backtest (Binance USDⓈ-M, SOL/BTC/ETH, 2020-09 to
/// 2026-12, 72h hold): a spike on a down bar did not continue, and a spike against the
/// trend did not either. The volume spike adds over plain trend-following on all three
/// coins; the trend filter alone does not explain it.
/// </summary>
public static class VolumeBreakoutScorer
{
    public static readonly TimeSpan BarWidth = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Mean 15-minute true range over the last <paramref name="count"/> CLOSED bars, signal
    /// bar included, as a fraction of each bar's close. The stop is sized off this, so it
    /// scales with the market instead of being a fixed percentage. Null when history is short.
    /// </summary>
    public static double? AtrPct(IReadOnlyList<KlineBar> bars, DateTime nowUtc, int count = 96)
    {
        var closed = bars.Where(b => b.OpenTime + BarWidth <= nowUtc).ToList();
        if (closed.Count < count + 1) return null;

        var sum = 0.0;
        for (var i = closed.Count - count; i < closed.Count; i++)
        {
            var b  = closed[i];
            var pc = closed[i - 1].Close;
            var tr = Math.Max(b.High - b.Low, Math.Max(Math.Abs(b.High - pc), Math.Abs(b.Low - pc)));
            sum += (double)(tr / b.Close);
        }
        return sum / count;
    }

    public static FlowVerdict Score(
        IReadOnlyList<KlineBar> bars, DateTime nowUtc, VolumeBreakoutSignal signal)
    {
        // A bar is usable only once it has closed: its volume is still growing before that.
        var closed = bars.Where(b => b.OpenTime + BarWidth <= nowUtc).ToList();

        var needed = Math.Max(signal.BaselineBars, signal.TrendBars) + 1;
        if (closed.Count < needed)
            return FlowVerdict.Abstain(
                "NOT_ENOUGH_BARS",
                $"Only {closed.Count} closed 15m bars; {needed} are needed for the " +
                $"{signal.BaselineBars}-bar volume baseline and the {signal.TrendBars}-bar trend.");

        var last = closed[^1];
        var prev = closed[^2];

        // The signal bar must be the one that has just closed; anything older is a missed
        // signal, not a fresh one.
        var sinceClose = nowUtc - (last.OpenTime + BarWidth);
        if (sinceClose >= BarWidth)
            return FlowVerdict.Abstain(
                "BARS_STALE",
                $"The newest closed bar ({last.OpenTime:HH:mm}) closed {sinceClose.TotalMinutes:F0} " +
                "min ago; the feed is behind, so there is no current bar to judge.");

        // Baseline is the bars BEFORE the signal bar, so the spike does not dilute itself.
        var baseline = closed
            .Skip(closed.Count - 1 - signal.BaselineBars)
            .Take(signal.BaselineBars)
            .Select(b => Math.Log((double)Math.Max(b.QuoteVolume, 1m)))
            .ToArray();

        var mean = baseline.Average();
        var std  = Math.Sqrt(baseline.Sum(v => (v - mean) * (v - mean)) / (baseline.Length - 1));

        if (std <= 0.0 || double.IsNaN(std))
            return FlowVerdict.Abstain("FLAT_VOLUME", "The volume baseline has no variance.");

        var z      = (Math.Log((double)Math.Max(last.QuoteVolume, 1m)) - mean) / std;
        var barPct = prev.Close > 0m ? (double)(last.Close / prev.Close - 1m) * 100.0 : 0.0;

        var trendRef = closed[^(signal.TrendBars + 1)].Close;
        var trendPct = trendRef > 0m ? (double)(last.Close / trendRef - 1m) * 100.0 : 0.0;

        var reading =
            $"{last.OpenTime:HH:mm} bar traded ${last.QuoteVolume / 1_000_000m:F1}M, " +
            $"{z:+0.00;-0.00}σ against 7 days, moved {barPct:+0.00;-0.00}%, " +
            $"14-day trend {trendPct:+0.0;-0.0}%";

        if (z < signal.SpikeSigma)
            return FlowVerdict.Abstain(
                "NO_SPIKE", $"{reading}. Under the {signal.SpikeSigma:F1}σ spike threshold.",
                0.0, z);

        if (barPct <= 0.0)
            return FlowVerdict.Abstain(
                "SPIKE_ON_DOWN_BAR",
                $"{reading}. A spike on a falling bar is a flush, and flushes did not continue.",
                0.0, z);

        if (trendPct <= 0.0)
            return FlowVerdict.Abstain(
                "SPIKE_AGAINST_TREND",
                $"{reading}. A breakout against a falling 14-day trend did not continue.",
                0.0, z);

        return new FlowVerdict(
            Actionable:          true,
            Side:                "LONG",
            AggregateOfi:        0.0,
            AggregateZ:          z,
            AgreeingVenues:      0,
            ParticipatingVenues: 1,
            DispersionBps:       0.0,
            AbstainCode:         "",
            Reason:              $"{reading}. Up bar on extreme volume inside an uptrend: buying " +
                                 "the breakout for a multi-day hold.",
            TriggerValue:        z);
    }
}
