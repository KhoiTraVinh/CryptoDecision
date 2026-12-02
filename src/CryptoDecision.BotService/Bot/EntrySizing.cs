using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>How large an entry should be, before the venue's contract grid is applied.</summary>
/// <param name="Size">The raw sizing decision, with the scalars that produced it.</param>
/// <param name="NotionalUsd">USD to commit, after the per-order ceiling.</param>
/// <param name="AskedNotionalUsd">
/// What sizing wanted before the ceiling. Equal to <paramref name="NotionalUsd"/> when the
/// ceiling did not bind.
/// </param>
/// <param name="RiskBased">
/// True when fixed-fractional risk sizing was used; false for a fixed notional or the
/// percentage-of-capital fallback.
/// </param>
/// <param name="VolatilityPct">
/// The daily volatility fed to the fallback rule, or null when it was not used. For logging.
/// </param>
public sealed record SizedEntry(
    PositionSize Size,
    decimal      NotionalUsd,
    decimal      AskedNotionalUsd,
    bool         RiskBased,
    decimal?     VolatilityPct)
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
    /// Volatility assumed when no feature row exists for today: the calibration point, so a
    /// missing reading neither shrinks nor inflates the position.
    /// </summary>
    private const decimal FallbackVolatilityPct = 2.0m;

    /// <summary>
    /// Picks the sizing rule:
    ///   1. a fixed notional set in the app, when there is one;
    ///   2. otherwise fixed-fractional risk, when the strategy supplied a stop;
    ///   3. otherwise percentage-of-capital scaled by volatility.
    /// Then applies the per-order ceiling.
    /// </summary>
    public static async Task<SizedEntry> ResolveAsync(
        IFeatureRepository featureRepo,
        string             symbol,
        decimal            capitalUsd,
        decimal            positionPct,
        decimal            riskPctPerTrade,
        decimal            maxOrderNotionalUsd,
        StopGeometry?      geometry,
        decimal            fixedNotionalUsd,
        CancellationToken  ct)
    {
        PositionSize size;
        decimal?     volatilityPct = null;
        bool         riskBased;

        // The app's amount is the position size, which is what makes its displayed
        // "max loss = amount × stop%" true.
        if (fixedNotionalUsd > 0m && geometry is { StopPct: > 0m } fixedGeom)
        {
            size      = PositionSizer.ResolveByNotional(fixedNotionalUsd, fixedGeom.StopPct);
            riskBased = false;
        }
        else if (geometry is { StopPct: > 0m } g)
        {
            size      = PositionSizer.ResolveByRisk(
                            capitalUsd, riskPctPerTrade, g.StopPct);
            riskBased = true;
        }
        else
        {
            var feature = await featureRepo.GetTodayAsync(symbol, ct);
            volatilityPct = feature?.Volatility ?? FallbackVolatilityPct;
            size          = PositionSizer.Resolve(
                                capitalUsd, positionPct, (double)volatilityPct.Value);
            riskBased     = false;
        }

        // The ceiling only ever shrinks the order. A non-positive ceiling means no ceiling,
        // not zero (paper mode does not validate it at startup, so this must not size $0).
        var asked    = size.NotionalUsd;
        var notional = maxOrderNotionalUsd > 0m ? Math.Min(asked, maxOrderNotionalUsd) : asked;

        return new SizedEntry(size, notional, asked, riskBased, volatilityPct);
    }
}
