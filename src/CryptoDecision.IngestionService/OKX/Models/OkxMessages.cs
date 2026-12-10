using System.Text.Json.Serialization;

namespace CryptoDecision.IngestionService.OKX.Models;

// OKX v5 public WebSocket: https://www.okx.com/docs-v5/en/#overview-websocket

public sealed record OkxTradeEvent(
    [property: JsonPropertyName("data")] OkxTrade[]? Data
);

public sealed record OkxTrade(
    [property: JsonPropertyName("instId")]  string InstId,   // "BTC-USDT"
    [property: JsonPropertyName("tradeId")] string TradeId,
    [property: JsonPropertyName("px")]      string Px,
    [property: JsonPropertyName("sz")]      string Sz,       // base currency
    [property: JsonPropertyName("side")]    string Side,     // taker side: "buy" | "sell"
    [property: JsonPropertyName("ts")]      string Ts        // unix ms
);
