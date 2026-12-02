using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.Telemetry;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>
/// Kafka batch publisher for Binance trades → binance.trade.* topics.
/// Refactored to extend KafkaTradePublisherBase (shared batching + flush logic).
///
/// Flush triggers (whichever comes first):
///   • BatchSize trades accumulated (default: 200)
///   • FlushInterval elapsed         (default: 100ms)
/// </summary>
public sealed class KafkaBatchPublisherWorker(
    TradeChannel channel,
    KafkaProducerService producer,
    IngestionMetrics metrics,
    IOptions<BatchSettings> batchSettings,
    ILogger<KafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, metrics, batchSettings, logger)
{
    protected override string ExchangeName => "BINANCE";

    /// <summary>Topic is derived, <c>&lt;exchange&gt;.trade.&lt;symbol&gt;</c>, as for every venue.</summary>
    protected override string GetTopic(string symbol) =>
        $"binance.trade.{symbol.ToLowerInvariant()}";
}
