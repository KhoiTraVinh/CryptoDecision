using CryptoDecision.IngestionService.Bitget;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.Telemetry;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Runs the Bitget WebSocket and completes its channel on shutdown.</summary>
public sealed class BitgetIngestionWorker(
    BitgetWebSocketClient wsClient,
    BitgetTradeChannel    tradeChannel,
    ILogger<BitgetIngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("BitgetIngestionWorker starting");
        await wsClient.RunAsync(stoppingToken);
        tradeChannel.Writer.TryComplete();
        logger.LogInformation("BitgetIngestionWorker stopped");
    }
}

/// <summary>Publishes Bitget trades to bitget.trade.* topics.</summary>
public sealed class BitgetKafkaBatchPublisherWorker(
    BitgetTradeChannel channel,
    KafkaProducerService producer,
    IngestionMetrics metrics,
    IOptions<BatchSettings> batchSettings,
    ILogger<BitgetKafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, metrics, batchSettings, logger)
{
    protected override string ExchangeName => "BITGET";

    protected override string GetTopic(string symbol) =>
        $"bitget.trade.{symbol.ToLowerInvariant()}";
}
