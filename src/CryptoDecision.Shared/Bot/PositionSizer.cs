namespace CryptoDecision.Shared.Bot;

/// <summary>The size an order should be, and the reasoning that produced it.</summary>
/// <param name="NotionalUsd">USD to commit, after every adjustment.</param>
/// <param name="AdjustedPct">Fraction of capital this represents.</param>
/// <param name="VolatilityScalar">How far volatility shrank the position (1.0 = untouched).</param>
public sealed record PositionSize(
    decimal NotionalUsd,
    decimal AdjustedPct,
    double  VolatilityScalar
);

/// <summary>
/// How large a position should be. Shared by the paper and live engines so the numbers
/// validated on paper are the numbers sent to the exchange.
/// </summary>
public static class PositionSizer
{
    /// <summary>Volatility the base position size is calibrated for, in percent.</summary>
    public const double BaseVolatilityPct = 2.0;

    /// <summary>
    /// Percentage-of-capital sizing, shrunk when volatility is above the calibration point
    /// (floored at half size, never scaled up). Used only when no stop distance is known.
    /// </summary>
    public static PositionSize Resolve(
        decimal capitalUsd,
        decimal positionPct,
        double  currentVolatilityPct)
    {
        var volScalar   = Math.Clamp(BaseVolatilityPct / Math.Max(currentVolatilityPct, 0.5), 0.5, 1.0);
        var adjustedPct = positionPct * (decimal)volScalar;

        return new PositionSize(
            NotionalUsd:      Math.Round(capitalUsd * adjustedPct, 2),
            AdjustedPct:      adjustedPct,
            VolatilityScalar: volScalar);
    }

    /// <summary>
    /// Sizes so that hitting the stop costs a fixed fraction of capital:
    /// <code>notional = (capital × riskPct) / stopPct</code>
    ///
    /// Replaces <see cref="Resolve"/> whenever a stop distance is known. The stop already
    /// carries the volatility information; also shrinking the size for volatility would
    /// adjust the same decision twice.
    /// </summary>
    /// <param name="riskPctOfCapital">Fraction of capital to lose if the stop is hit.</param>
    /// <param name="stopPct">
    /// Distance from entry to the stop, as a fraction. Must be positive — a zero stop implies
    /// an unbounded position, so it is refused.
    /// </param>
    public static PositionSize ResolveByRisk(
        decimal capitalUsd,
        decimal riskPctOfCapital,
        decimal stopPct)
    {
        if (stopPct <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(stopPct), stopPct,
                "Stop distance must be positive; sizing off a zero stop implies an unbounded position.");

        var riskUsd  = capitalUsd * Math.Max(0m, riskPctOfCapital);
        var notional = riskUsd / stopPct;

        return new PositionSize(
            NotionalUsd:      Math.Round(notional, 2),
            AdjustedPct:      capitalUsd > 0m ? notional / capitalUsd : 0m,
            VolatilityScalar: 1.0);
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
    public static PositionSize ResolveByNotional(decimal notionalUsd, decimal stopPct)
    {
        if (stopPct <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(stopPct), stopPct,
                "Stop distance must be positive; a named notional with no stop is an unprotected position.");

        if (notionalUsd <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(notionalUsd), notionalUsd,
                "A named notional must be positive; 0 means 'use the risk rule' and is handled by the caller.");

        return new PositionSize(
            NotionalUsd:      Math.Round(notionalUsd, 2),
            // Not derived from capital, so this reports the share the stop risks instead.
            AdjustedPct:      stopPct,
            VolatilityScalar: 1.0);
    }
}
