using CryptoDecision.IngestionService.Binance;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.Telemetry;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Runs the Binance futures WebSocket and completes its channel on shutdown.</summary>
public sealed class BinancePerpIngestionWorker(
    BinancePerpWebSocketClient wsClient,
    BinancePerpTradeChannel    tradeChannel,
    ILogger<BinancePerpIngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("BinancePerpIngestionWorker starting");
        await wsClient.RunAsync(stoppingToken);
        tradeChannel.Writer.TryComplete();
        logger.LogInformation("BinancePerpIngestionWorker stopped");
    }
}

/// <summary>Publishes Binance futures trades to binance.perp.trade.* topics.</summary>
public sealed class BinancePerpKafkaBatchPublisherWorker(
    BinancePerpTradeChannel channel,
    KafkaProducerService producer,
    IngestionMetrics metrics,
    IOptions<BatchSettings> batchSettings,
    ILogger<BinancePerpKafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, metrics, batchSettings, logger)
{
    protected override string ExchangeName => "BINANCE_PERP";

    protected override string GetTopic(string symbol) =>
        $"binance.perp.trade.{symbol.ToLowerInvariant()}";
}
