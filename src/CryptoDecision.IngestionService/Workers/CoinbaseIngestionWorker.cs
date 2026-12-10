using CryptoDecision.IngestionService.Coinbase;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.Telemetry;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Runs the Coinbase WebSocket and completes its channel on shutdown.</summary>
public sealed class CoinbaseIngestionWorker(
    CoinbaseWebSocketClient wsClient,
    CoinbaseTradeChannel    tradeChannel,
    ILogger<CoinbaseIngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CoinbaseIngestionWorker starting");
        await wsClient.RunAsync(stoppingToken);
        tradeChannel.Writer.TryComplete();
        logger.LogInformation("CoinbaseIngestionWorker stopped");
    }
}

/// <summary>Publishes Coinbase trades to coinbase.trade.* topics.</summary>
public sealed class CoinbaseKafkaBatchPublisherWorker(
    CoinbaseTradeChannel channel,
    KafkaProducerService producer,
    IngestionMetrics metrics,
    IOptions<BatchSettings> batchSettings,
    ILogger<CoinbaseKafkaBatchPublisherWorker> logger)
    : KafkaTradePublisherBase(channel.Reader, producer, metrics, batchSettings, logger)
{
    protected override string ExchangeName => "COINBASE";

    protected override string GetTopic(string symbol) =>
        $"coinbase.trade.{symbol.ToLowerInvariant()}";
}
