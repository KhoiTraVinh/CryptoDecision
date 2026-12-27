using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Publishes Binance trades to binance.trade.* topics.</summary>
public sealed class KafkaBatchPublisherWorker(
    TradeChannel channel,
    KafkaProducerService producer,
    IOptions<BatchSettings> batchSettings,
    ILogger<KafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, batchSettings, logger)
{
    protected override string ExchangeName => "BINANCE";

    protected override string GetTopic(string symbol) =>
        $"binance.trade.{symbol.ToLowerInvariant()}";
}
