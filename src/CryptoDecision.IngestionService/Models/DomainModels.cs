namespace CryptoDecision.IngestionService.Models;

/// <summary>Normalized trade, independent of any exchange's wire format.</summary>
public sealed record Trade(
    string Symbol,          // "BTCUSDT"
    long   TradeId,
    decimal Price,
    decimal Quantity,
    decimal QuoteQty,       // Price * Quantity
    bool    IsBuyerMaker,   // true = sell-initiated
    DateTimeOffset TradeTime
)
{
    // Serialized into the Kafka payload, so kept although nothing here reads it.
    public bool IsWhaleTrade => QuoteQty > 100_000m;
}

/// <summary>Normalized 1-minute OHLCV candle.</summary>
public sealed record Kline(
    string  Symbol,
    DateTimeOffset OpenTime,
    DateTimeOffset CloseTime,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume,
    decimal QuoteVolume,
    int     NumberOfTrades,
    bool    IsClosed
);

/// <summary>Kafka envelope for a batch of trades on one symbol.</summary>
public sealed record TradeBatch(
    string         Exchange,
    string         Symbol,
    DateTimeOffset BatchTimestamp,
    IReadOnlyList<Trade> Trades
);

/// <summary>Kafka envelope for one kline.</summary>
public sealed record KlineBatch(
    string  Exchange,
    string  Symbol,
    string  Interval,
    DateTimeOffset BatchTimestamp,
    Kline   Kline
);
