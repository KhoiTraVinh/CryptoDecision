using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.Models;
using CryptoDecision.IngestionService.Serialization;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Publishes each closed 1m kline to Kafka, unbatched (one per minute per symbol).</summary>
public sealed class KlinePublisherWorker(
    KlineChannel channel,
    KafkaProducerService producer,
    ILogger<KlinePublisherWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("KlinePublisherWorker starting");

        await foreach (var kline in channel.Reader.ReadAllAsync(stoppingToken))
        {
            if (!kline.IsClosed) continue;

            var batch = new KlineBatch(
                Exchange:       "binance",
                Symbol:         kline.Symbol,
                Interval:       "1m",
                BatchTimestamp: DateTimeOffset.UtcNow,
                Kline:          kline);

            var topic = $"binance.kline.1m.{kline.Symbol.ToLowerInvariant()}";

            await producer.PublishAsync(
                topic, key: kline.Symbol, batch, KafkaProducerJsonContext.Default.KlineBatch, stoppingToken);

            logger.LogInformation(
                "Published closed kline {Symbol} O={Open} H={High} L={Low} C={Close} V={Volume}",
                kline.Symbol, kline.Open, kline.High, kline.Low, kline.Close, kline.Volume);
        }

        logger.LogInformation("KlinePublisherWorker stopped");
    }
}
