using System.Text.Json.Serialization;
using CryptoDecision.IngestionService.Binance.Models;

namespace CryptoDecision.IngestionService.Serialization;

/// <summary>Source-generated deserializer for Binance stream messages.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CombinedStreamMessage))]
[JsonSerializable(typeof(BinanceTradeMessage))]
[JsonSerializable(typeof(BinanceAggTradeMessage))]
[JsonSerializable(typeof(BinanceKlineMessage))]
[JsonSerializable(typeof(BinanceKlineData))]
public partial class BinanceJsonContext : JsonSerializerContext
{
}
