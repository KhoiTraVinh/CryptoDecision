namespace CryptoDecision.Shared.Bot;

/// <summary>Trading fees, defined once so paper fills, stops and the risk report agree.</summary>
public static class TradingCosts
{
    /// <summary>OKX perpetual swap maker fee, one leg. Lv1: 0.02%.</summary>
    public const decimal OkxMakerFeeRate = 0.0002m;

    /// <summary>OKX perpetual swap taker fee, one leg. Lv1: 0.05%.</summary>
    public const decimal OkxTakerFeeRate = 0.0005m;

    /// <summary>Taker in and out (10 bps): the conservative assumption before the fill is known.</summary>
    public const decimal TakerRoundTrip = OkxTakerFeeRate * 2m;
}
