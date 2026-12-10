using System.Text.Json.Serialization;
using CryptoDecision.IngestionService.Models;

namespace CryptoDecision.IngestionService.Serialization;

/// <summary>Source-generated serializer for Kafka payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TradeBatch))]
[JsonSerializable(typeof(KlineBatch))]
public partial class KafkaProducerJsonContext : JsonSerializerContext
{
}
