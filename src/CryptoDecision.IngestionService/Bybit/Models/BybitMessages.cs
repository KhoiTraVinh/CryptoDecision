using System.Text.Json.Serialization;

namespace CryptoDecision.IngestionService.Bybit.Models;

// Bybit v5 public spot: https://bybit-exchange.github.io/docs/v5/websocket/public/trade

public sealed record BybitTradeEvent(
    [property: JsonPropertyName("data")] BybitTrade[]? Data
);

public sealed record BybitTrade(
    [property: JsonPropertyName("T")] long   Timestamp,  // unix ms
    [property: JsonPropertyName("s")] string Symbol,     // "BTCUSDT"
    [property: JsonPropertyName("S")] string Side,       // taker side: "Buy" | "Sell"
    [property: JsonPropertyName("v")] string Volume,     // base quantity
    [property: JsonPropertyName("p")] string Price,
    [property: JsonPropertyName("i")] string TradeId
);
