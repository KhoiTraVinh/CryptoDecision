using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace CryptoDecision.ProcessorService.Kafka;

/// <summary>
/// Kafka consumer base with at-least-once delivery: offsets are committed manually and only
/// after successful processing; failures back off exponentially; W3C traceparent is
/// continued from IngestionService.
///
/// On failure the consumer SEEKS back to the failed offset. Merely not committing is not
/// enough — the fetch position has already advanced, so the next successful commit would
/// bury the failed message permanently. Redelivery is bounded by
/// <see cref="ConsumerSettings.MaxDeliveryAttempts"/>; giving up logs the full payload at
/// Critical so it can be replayed by hand.
/// </summary>
public abstract class KafkaConsumerBase<TMessage> : BackgroundService
    where TMessage : class
{
    private readonly ILogger _logger;
    private readonly string[] _topics;
    private readonly ConsumerSettings _settings;
    private readonly ActivitySource _activitySource;
    private readonly IMessageDeserializer<TMessage> _deserializer;

    protected KafkaConsumerBase(
        IOptions<ConsumerSettings> settings,
        ActivitySource activitySource,
        IMessageDeserializer<TMessage> deserializer,
        string[] topics,
        ILogger logger)
    {
        _settings       = settings.Value;
        _activitySource = activitySource;
        _deserializer   = deserializer;
        _topics         = topics;
        _logger         = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Consume() blocks; yield first so StartAsync can start the other hosted services.
        await Task.Yield();

        var config = new ConsumerConfig
        {
            BootstrapServers       = _settings.BootstrapServers,
            GroupId                = _settings.GroupId,
            AutoOffsetReset        = AutoOffsetReset.Earliest,
            EnableAutoCommit       = false,          // we commit manually after DB write
            MaxPollIntervalMs      = 300_000,        // 5 minutes max between polls
            SessionTimeoutMs       = 45_000,
            FetchMinBytes          = 1,
            FetchWaitMaxMs         = 500
        };

        using var consumer = new ConsumerBuilder<string, string>(config)
            .SetErrorHandler((_, e) =>
                _logger.LogError("Kafka consumer error [{Code}]: {Reason}", e.Code, e.Reason))
            .SetPartitionsAssignedHandler((_, p) =>
                _logger.LogInformation("Partitions assigned: {Partitions}", string.Join(",", p)))
            .SetPartitionsRevokedHandler((_, p) =>
                _logger.LogInformation("Partitions revoked: {Partitions}", string.Join(",", p)))
            .Build();

        consumer.Subscribe(_topics);
        _logger.LogInformation("{Consumer} subscribed to: {Topics}", GetType().Name, string.Join(", ", _topics));

        var backoff = TimeSpan.FromSeconds(1);

        // The offset being retried and its consecutive failure count.
        TopicPartitionOffset? retrying = null;
        var attempts = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumeResult<string, string>? cr = null;
            try
            {
                cr = consumer.Consume(TimeSpan.FromMilliseconds(500));
                if (cr is null) continue;

                ActivityContext parentCtx = default;
                if (cr.Message.Headers?.TryGetLastBytes("traceparent", out var tpBytes) == true)
                {
                    var tpValue = Encoding.UTF8.GetString(tpBytes);
                    ActivityContext.TryParse(tpValue, null, out parentCtx);
                }

                using var activity = _activitySource.StartActivity(
                    $"kafka.consume {cr.Topic}", ActivityKind.Consumer, parentCtx);
                activity?.SetTag("messaging.system", "kafka");
                activity?.SetTag("messaging.kafka.topic", cr.Topic);
                activity?.SetTag("messaging.kafka.partition", cr.Partition.Value);
                activity?.SetTag("messaging.kafka.offset", cr.Offset.Value);

                var message = _deserializer.Deserialize(cr.Message.Value);

                if (message is null)
                {
                    // Skipped, not retried: it would deserialise to null forever. Logged with
                    // the payload, since these rows are lost.
                    _logger.LogError(
                        "Null deserialization on {Topic}[{Partition}]@{Offset} — skipping. The trades " +
                        "in this batch will never be persisted. Payload: {Payload}",
                        cr.Topic, cr.Partition.Value, cr.Offset.Value, cr.Message.Value);

                    consumer.Commit(cr);  // skip poison pill
                    retrying = null;
                    attempts = 0;
                    continue;
                }

                await ProcessAsync(message, cr.Topic, stoppingToken);

                // Commit only after successful processing.
                consumer.Commit(cr);
                backoff  = TimeSpan.FromSeconds(1);   // reset on success
                retrying = null;
                attempts = 0;

                _logger.LogDebug("Committed {Topic}[{Partition}]@{Offset}",
                    cr.Topic, cr.Partition.Value, cr.Offset.Value);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ConsumeException ex)
            {
                _logger.LogError(ex, "Kafka consume exception — retrying in {Backoff}s", backoff.TotalSeconds);
                await Task.Delay(backoff, stoppingToken);
                backoff = Cap(backoff * 2);
            }
            catch (Exception ex)
            {
                if (cr is null)
                {
                    // Nothing was consumed, so there is nothing to rewind to.
                    _logger.LogError(ex, "Consume loop failed before a message was read — retry in {B}s",
                        backoff.TotalSeconds);
                    await Task.Delay(backoff, stoppingToken);
                    backoff = Cap(backoff * 2);
                    continue;
                }

                // A different offset starts its own attempt count.
                if (retrying is null || !retrying.TopicPartition.Equals(cr.TopicPartition)
                                     || retrying.Offset != cr.Offset)
                {
                    retrying = cr.TopicPartitionOffset;
                    attempts = 0;
                }

                attempts++;

                if (attempts >= _settings.MaxDeliveryAttempts)
                {
                    // Giving up is data loss; the full payload is the only remaining copy.
                    _logger.LogCritical(ex,
                        "Giving up on {Topic}[{P}]@{O} after {Attempts} attempts — COMMITTING PAST IT. " +
                        "These rows will never be persisted. Payload follows so it can be replayed by " +
                        "hand: {Payload}",
                        cr.Topic, cr.Partition.Value, cr.Offset.Value, attempts, cr.Message.Value);

                    consumer.Commit(cr);
                    retrying = null;
                    attempts = 0;
                    backoff  = TimeSpan.FromSeconds(1);
                    continue;
                }

                _logger.LogError(ex,
                    "Processing failed for {Topic}[{P}]@{O} (attempt {Attempt}/{Max}) — seeking back " +
                    "to that offset and retrying in {B}s",
                    cr.Topic, cr.Partition.Value, cr.Offset.Value,
                    attempts, _settings.MaxDeliveryAttempts, backoff.TotalSeconds);

                // Rewind, so the next Consume returns this message again.
                try
                {
                    consumer.Seek(cr.TopicPartitionOffset);
                }
                catch (KafkaException seekEx)
                {
                    // Partition revoked by a rebalance; the new owner resumes from the last
                    // commit, which is before this message.
                    _logger.LogWarning(seekEx,
                        "Could not seek back to {Topic}[{P}]@{O}; the partition was most likely " +
                        "reassigned. The new owner resumes from the last commit, which is before " +
                        "this message.",
                        cr.Topic, cr.Partition.Value, cr.Offset.Value);
                }

                await Task.Delay(backoff, stoppingToken);
                backoff = Cap(backoff * 2);
            }
        }

        consumer.Close();
        _logger.LogInformation("{Consumer} closed", GetType().Name);
    }

    protected abstract Task ProcessAsync(TMessage message, string topic, CancellationToken ct);

    private static TimeSpan Cap(TimeSpan t) =>
        t > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : t;
}

public sealed class ConsumerSettings
{
    public const string Section = "Kafka";
    public string BootstrapServers { get; set; } = "localhost:9092";
    public string GroupId          { get; set; } = "processor-group";
    // Empty defaults on purpose: the binder merges array defaults with config values,
    // producing duplicate topics that librdkafka rejects.
    public string[] TradeTopics    { get; set; } = [];
    public string[] KlineTopics    { get; set; } = [];

    /// <summary>
    /// How many times one message is redelivered before the consumer commits past it. Bounded
    /// because a permanently bad message would otherwise block everything behind it; 10 at the
    /// capped 60-second backoff outlasts a Postgres restart.
    /// </summary>
    public int MaxDeliveryAttempts { get; set; } = 10;
}
