namespace CryptoDecision.Shared.Signals;

/// <summary>One venue's aggressive flow over one 15-minute bucket; a row of flow_bars_15m.</summary>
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

    /// <summary>Volume-weighted order-flow imbalance in [-1, +1]; zero for an empty bucket.</summary>
    public double Ofi
    {
        get
        {
            var total = TotalVolumeUsd;
            return total > 0m ? (double)((BuyVolumeUsd - SellVolumeUsd) / total) : 0.0;
        }
    }
}
