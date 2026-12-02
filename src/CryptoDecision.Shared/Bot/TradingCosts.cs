namespace CryptoDecision.Shared.Bot;

/// <summary>
/// What a round trip on this account costs, defined once so paper fills, stop placement and
/// the risk report all agree.
/// </summary>
public static class TradingCosts
{
    /// <summary>OKX perpetual swap maker fee, one leg. Lv1: 0.02%.</summary>
    public const decimal OkxMakerFeeRate = 0.0002m;

    /// <summary>OKX perpetual swap taker fee, one leg. Lv1: 0.05%.</summary>
    public const decimal OkxTakerFeeRate = 0.0005m;

    /// <summary>
    /// 10 bps: taker in and taker out. Used where the cost must be assumed before it is known
    /// whether the entry fills as maker — erring high fails toward not trading.
    /// </summary>
    public const decimal TakerRoundTrip = OkxTakerFeeRate * 2m;
}
