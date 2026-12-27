using CryptoDecision.ProcessorService.Kafka;
using CryptoDecision.ProcessorService.Models;
using CryptoDecision.ProcessorService.Persistence;
using Microsoft.Extensions.Options;

namespace CryptoDecision.ProcessorService.Workers;

/// <summary>Bulk-inserts Kafka trade batches via COPY; the offset commits only after success.</summary>
public sealed class TradeProcessorWorker(
    TradeRepository repo,
    IOptions<ConsumerSettings> settings,
    IMessageDeserializer<TradeBatch> deserializer,
    ILogger<TradeProcessorWorker> logger)
    : KafkaConsumerBase<TradeBatch>(settings, deserializer, settings.Value.TradeTopics, logger)
{
    protected override async Task ProcessAsync(TradeBatch batch, CancellationToken ct)
    {
        logger.LogDebug(
            "Processing {Symbol} trade batch: {Count} trades, timestamp={Ts}",
            batch.Symbol, batch.Trades.Count, batch.BatchTimestamp);

        if (batch.Trades.Count == 0) return;

        var whales = batch.Trades.Count(t => t.IsWhaleTrade);
        if (whales > 0)
            logger.LogInformation("🐋 {Count} whale trade(s) detected in {Symbol} batch", whales, batch.Symbol);

        await repo.BulkInsertTradesAsync(batch.Exchange.ToUpperInvariant(), batch.Trades, ct);
    }
}

/// <summary>Upserts closed 1m klines from Kafka into klines_1m.</summary>
public sealed class KlineProcessorWorker(
    TradeRepository repo,
    IOptions<ConsumerSettings> settings,
    IMessageDeserializer<KlineBatch> deserializer,
    ILogger<KlineProcessorWorker> logger)
    : KafkaConsumerBase<KlineBatch>(settings, deserializer, settings.Value.KlineTopics, logger)
{
    protected override async Task ProcessAsync(KlineBatch batch, CancellationToken ct)
    {
        if (!batch.Kline.IsClosed) return;

        logger.LogDebug(
            "Upserting closed kline {Symbol} [{OpenTime}] O={O} H={H} L={L} C={C}",
            batch.Symbol, batch.Kline.OpenTime,
            batch.Kline.Open, batch.Kline.High, batch.Kline.Low, batch.Kline.Close);

        await repo.UpsertKlineAsync(batch.Kline, ct);
    }
}
