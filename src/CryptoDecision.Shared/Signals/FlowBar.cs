namespace CryptoDecision.Shared.Signals;

/// <summary>
/// One venue's aggressive-flow activity over one clock-aligned 15-minute bucket; mirrors a
/// row of flow_bars_15m. Stored as sums, not ratios, because ratios cannot be re-aggregated.
/// </summary>
/// <param name="MaxBuyUsd">Largest single aggressive buy in the bucket.</param>
public sealed record FlowBar(
    string   Exchange,
    DateTime BucketStart,
    decimal  BuyVolumeUsd,
    decimal  SellVolumeUsd,
    int      BuyCount,
    int      SellCount,
    decimal  MaxBuyUsd,
    decimal  MaxSellUsd,
    decimal  Vwap)
{
    public decimal TotalVolumeUsd => BuyVolumeUsd + SellVolumeUsd;

    /// <summary>
    /// Volume-weighted order-flow imbalance in [-1, +1]; zero for an empty bucket. Volume,
    /// not trade count, measures pressure.
    /// </summary>
    public double Ofi
    {
        get
        {
            var total = TotalVolumeUsd;
            return total > 0m ? (double)((BuyVolumeUsd - SellVolumeUsd) / total) : 0.0;
        }
    }
}
