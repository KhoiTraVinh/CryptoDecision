using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>Entry size before the venue's contract grid; asked is the size before the ceiling.</summary>
public sealed record SizedEntry(decimal NotionalUsd, decimal AskedNotionalUsd, bool RiskBased)
{
    public bool CapBound => AskedNotionalUsd > NotionalUsd;
}

/// <summary>Shared sizing for the paper and live engines, so they cannot drift apart.</summary>
public static class EntrySizing
{
    /// <summary>
    /// The app's fixed amount when set, else fixed-fractional risk over the stop; then the
    /// per-order ceiling. Throws without a stop.
    /// </summary>
    public static SizedEntry Resolve(
        decimal       capitalUsd,
        decimal       riskPctPerTrade,
        decimal       maxOrderNotionalUsd,
        StopGeometry? geometry,
        decimal       fixedNotionalUsd)
    {
        if (geometry is not { StopPct: > 0m } g)
            throw new InvalidOperationException(
                "The entry carries no stop distance, so it cannot be sized or protected. No order was placed.");

        // The app's amount is the position size, so its "max loss = amount × stop%" holds.
        var riskBased = fixedNotionalUsd <= 0m;
        var asked = riskBased
            ? PositionSizer.ResolveByRisk(capitalUsd, riskPctPerTrade, g.StopPct)
            : PositionSizer.ResolveByNotional(fixedNotionalUsd, g.StopPct);

        // A non-positive ceiling means none (paper mode never validates it).
        var notional = maxOrderNotionalUsd > 0m ? Math.Min(asked, maxOrderNotionalUsd) : asked;

        return new SizedEntry(notional, asked, riskBased);
    }
}
