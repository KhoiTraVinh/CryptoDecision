using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.OKX;
using CryptoDecision.IngestionService.Telemetry;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Runs the OKX WebSocket and completes its channel on shutdown.</summary>
public sealed class OkxIngestionWorker(
    OkxWebSocketClient wsClient,
    OkxTradeChannel    tradeChannel,
    ILogger<OkxIngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OkxIngestionWorker starting");
        await wsClient.RunAsync(stoppingToken);
        tradeChannel.Writer.TryComplete();
        logger.LogInformation("OkxIngestionWorker stopped");
    }
}

/// <summary>Publishes OKX trades to okx.trade.* topics.</summary>
public sealed class OkxKafkaBatchPublisherWorker(
    OkxTradeChannel channel,
    KafkaProducerService producer,
    IngestionMetrics metrics,
    IOptions<BatchSettings> batchSettings,
    ILogger<OkxKafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, metrics, batchSettings, logger)
{
    protected override string ExchangeName => "OKX";

    protected override string GetTopic(string symbol) =>
        $"okx.trade.{symbol.ToLowerInvariant()}";
}
