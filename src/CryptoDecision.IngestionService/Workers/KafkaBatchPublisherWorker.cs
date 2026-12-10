using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.Telemetry;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Publishes Binance trades to binance.trade.* topics.</summary>
public sealed class KafkaBatchPublisherWorker(
    TradeChannel channel,
    KafkaProducerService producer,
    IngestionMetrics metrics,
    IOptions<BatchSettings> batchSettings,
    ILogger<KafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, metrics, batchSettings, logger)
{
    protected override string ExchangeName => "BINANCE";

    protected override string GetTopic(string symbol) =>
        $"binance.trade.{symbol.ToLowerInvariant()}";
}
