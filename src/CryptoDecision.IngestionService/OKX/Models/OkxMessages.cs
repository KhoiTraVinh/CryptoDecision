using System.Text.Json.Serialization;

namespace CryptoDecision.IngestionService.OKX.Models;

// OKX v5 WebSocket public API wire format.
// Docs: https://www.okx.com/docs-v5/en/#overview-websocket

public sealed record OkxTradeEvent(
    [property: JsonPropertyName("data")] OkxTrade[]? Data
);

/// <summary>Single trade record from OKX trades channel.</summary>
public sealed record OkxTrade(
    [property: JsonPropertyName("instId")]  string InstId,   // e.g. "BTC-USDT"
    [property: JsonPropertyName("tradeId")] string TradeId,
    [property: JsonPropertyName("px")]      string Px,       // price string
    [property: JsonPropertyName("sz")]      string Sz,       // size in base currency
    [property: JsonPropertyName("side")]    string Side,     // "buy" | "sell" (taker side)
    [property: JsonPropertyName("ts")]      string Ts        // unix ms timestamp
);

