using System.Text.Json.Serialization;
using CryptoDecision.ProcessorService.Models;

namespace CryptoDecision.ProcessorService.Serialization;

/// <summary>Source-generated JSON context for consumed Kafka batches.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TradeBatch))]
[JsonSerializable(typeof(KlineBatch))]
public partial class KafkaConsumerJsonContext : JsonSerializerContext
{
}
