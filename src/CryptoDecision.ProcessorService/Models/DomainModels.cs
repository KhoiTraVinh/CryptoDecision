namespace CryptoDecision.ProcessorService.Models;

/// <summary>Normalized trade deserialized from Kafka TradeBatch envelope.</summary>
public sealed record Trade(
    string         Symbol,
    long           TradeId,
    decimal        Price,
    decimal        Quantity,
    decimal        QuoteQty,
    bool           IsBuyerMaker,
    DateTimeOffset TradeTime
)
{
    public bool IsWhaleTrade => QuoteQty > 100_000m;
}

/// <summary>Kafka batch envelope from IngestionService.</summary>
public sealed record TradeBatch(
    string               Exchange,
    string               Symbol,
    DateTimeOffset       BatchTimestamp,
    IReadOnlyList<Trade> Trades
);

public sealed record Kline(
    string         Symbol,
    DateTimeOffset OpenTime,
    DateTimeOffset CloseTime,
    decimal        Open,
    decimal        High,
    decimal        Low,
    decimal        Close,
    decimal        Volume,
    decimal        QuoteVolume,
    int            NumberOfTrades,
    bool           IsClosed
);

public sealed record KlineBatch(
    string         Exchange,
    string         Symbol,
    string         Interval,
    DateTimeOffset BatchTimestamp,
    Kline          Kline
);

