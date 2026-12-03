using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>How large an entry should be, before the venue's contract grid is applied.</summary>
/// <param name="NotionalUsd">USD to commit, after the per-order ceiling.</param>
/// <param name="AskedNotionalUsd">
/// What sizing wanted before the ceiling. Equal to <paramref name="NotionalUsd"/> when the
/// ceiling did not bind.
/// </param>
/// <param name="RiskBased">True when fixed-fractional risk sizing was used; false for a fixed notional.</param>
public sealed record SizedEntry(decimal NotionalUsd, decimal AskedNotionalUsd, bool RiskBased)
{
    /// <summary>Whether the per-order ceiling shrank this order.</summary>
    public bool CapBound => AskedNotionalUsd > NotionalUsd;
}

/// <summary>
/// The sizing decision for both the paper and live engines, so they cannot drift apart.
/// Each engine still does its own logging.
/// </summary>
public static class EntrySizing
{
    /// <summary>
    /// The app's fixed amount per trade when one is set, otherwise fixed-fractional risk over
    /// the stop; then the per-order ceiling. A position without a stop is never sized.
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

        // The app's amount is the position size, which is what makes its displayed
        // "max loss = amount × stop%" true.
        var riskBased = fixedNotionalUsd <= 0m;
        var asked = riskBased
            ? PositionSizer.ResolveByRisk(capitalUsd, riskPctPerTrade, g.StopPct)
            : PositionSizer.ResolveByNotional(fixedNotionalUsd, g.StopPct);

        // The ceiling only ever shrinks the order. A non-positive ceiling means no ceiling,
        // not zero (paper mode does not validate it at startup, so this must not size $0).
        var notional = maxOrderNotionalUsd > 0m ? Math.Min(asked, maxOrderNotionalUsd) : asked;

        return new SizedEntry(notional, asked, riskBased);
    }
}
