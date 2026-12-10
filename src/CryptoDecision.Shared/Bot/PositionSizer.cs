namespace CryptoDecision.Shared.Bot;

/// <summary>Position size in USD notional, shared by the paper and live engines.</summary>
public static class PositionSizer
{
    /// <summary>Sizes so hitting the stop costs a fixed fraction of capital: (capital × riskPct) / stopPct.</summary>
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
    /// Sizes from the app's "amount per trade". <paramref name="stopPct"/> is unused for size but
    /// must be positive so a broken geometry cannot open an unprotected position.
    /// </summary>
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
