namespace CryptoDecision.Shared.Bot;

/// <summary>
/// How large a position should be, in USD notional. Shared by the paper and live engines so
/// the numbers validated on paper are the numbers sent to the exchange.
/// </summary>
public static class PositionSizer
{
    /// <summary>
    /// Sizes so that hitting the stop costs a fixed fraction of capital:
    /// <code>notional = (capital × riskPct) / stopPct</code>
    /// The stop already carries the volatility information, so nothing else scales the size.
    /// </summary>
    /// <param name="riskPctOfCapital">Fraction of capital to lose if the stop is hit.</param>
    /// <param name="stopPct">
    /// Distance from entry to the stop, as a fraction. Must be positive — a zero stop implies
    /// an unbounded position, so it is refused.
    /// </param>
    public static decimal ResolveByRisk(decimal capitalUsd, decimal riskPctOfCapital, decimal stopPct)
    {
        if (stopPct <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(stopPct), stopPct,
                "Stop distance must be positive; sizing off a zero stop implies an unbounded position.");

        var riskUsd = capitalUsd * Math.Max(0m, riskPctOfCapital);
        return Math.Round(riskUsd / stopPct, 2);
    }

    /// <summary>
    /// Sizes from a notional named outright — the app's "amount per trade". The risk that
    /// follows is whatever the stop makes it (the app shows amount × stop%).
    /// </summary>
    /// <param name="notionalUsd">Position size in USD. Must be positive.</param>
    /// <param name="stopPct">
    /// Distance to the stop. Not used for the size; required positive so a broken geometry
    /// cannot produce an unprotected position.
    /// </param>
    public static decimal ResolveByNotional(decimal notionalUsd, decimal stopPct)
    {
        if (stopPct <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(stopPct), stopPct,
                "Stop distance must be positive; a named notional with no stop is an unprotected position.");

        if (notionalUsd <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(notionalUsd), notionalUsd,
                "A named notional must be positive; 0 means 'use the risk rule' and is handled by the caller.");

        return Math.Round(notionalUsd, 2);
    }
}
