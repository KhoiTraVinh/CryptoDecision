using CryptoDecision.ProcessorService.Persistence;
using CryptoDecision.ProcessorService.Telemetry;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CryptoDecision.ProcessorService.Workers;

/// <summary>
/// Daily-feature aggregation and trade-partition lifecycle:
///   1. Recompute today's daily_feature_table row each cycle; refresh yesterday's once
///      when the UTC day rolls over.
///   2. Create the next two days' trade partitions ahead of time.
///   3. Drop partitions past the raw-trade retention window.
///
/// Each feature run aggregates a whole day of trades, so the cadence is kept slow.
/// </summary>
public sealed class FeatureAggregationWorker(
    FeatureRepository featureRepo,
    DatabaseInitializer dbInit,
    NpgsqlDataSource dataSource,
    ProcessorMetrics metrics,
    IOptions<FeatureSettings> settings,
    ILogger<FeatureAggregationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("FeatureAggregationWorker starting");

        // Run once at startup (catch up if service was down)
        await RunCycleAsync(stoppingToken);

        using var timer = new PeriodicTimer(settings.Value.AggregationInterval);
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            await RunCycleAsync(stoppingToken);
    }

    private DateOnly _yesterdayRefreshedFor = DateOnly.MinValue;

    private async Task RunCycleAsync(CancellationToken ct)
    {
        var today    = DateOnly.FromDateTime(DateTime.UtcNow);
        var symbols  = settings.Value.Symbols;

        foreach (var symbol in symbols)
        {
            try
            {
                await featureRepo.UpsertDailyFeatureAsync(symbol, today, ct);
                metrics.FeaturesComputed.Add(1, new KeyValuePair<string, object?>("symbol", symbol));

                // Yesterday only once per new UTC day: late trades arrive within seconds,
                // so one pass after rollover catches them, and each pass scans a full day.
                if (_yesterdayRefreshedFor != today)
                {
                    await featureRepo.UpsertDailyFeatureAsync(symbol, today.AddDays(-1), ct);
                    logger.LogInformation(
                        "Refreshed yesterday's features for {Symbol} after the UTC day rolled over.",
                        symbol);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Feature aggregation failed for {Symbol} {Date}", symbol, today);
            }
        }

        _yesterdayRefreshedFor = today;

        // ── Partition lifecycle ───────────────────────────────────────────────
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await dbInit.EnsureDailyPartitionAsync(conn, DateTime.UtcNow.Date.AddDays(1), ct);
            await dbInit.EnsureDailyPartitionAsync(conn, DateTime.UtcNow.Date.AddDays(2), ct);

            await DropExpiredPartitionsAsync(conn, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Partition maintenance failed");
        }
    }

    /// <summary>
    /// Drops trade partitions past the retention window, bounding the table. Raw trades are
    /// kept for a while because they back the Kafka dedup index, let buckets be recomputed,
    /// and show exactly what traded at an entry; flow_bars_15m is what is kept forever.
    /// </summary>
    private async Task DropExpiredPartitionsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var retainDays = settings.Value.RawTradeRetentionDays;

        if (retainDays <= 0)
        {
            logger.LogDebug("Raw trade retention is disabled (RawTradeRetentionDays={Days}).", retainDays);
            return;
        }

        await using var cmd = new NpgsqlCommand("SELECT drop_old_trade_partitions(@days)", conn);
        cmd.Parameters.AddWithValue("days", retainDays);

        var dropped = await cmd.ExecuteScalarAsync(ct);
        var count   = dropped is int i ? i : 0;

        if (count > 0)
            logger.LogInformation(
                "Dropped {Count} trade partition(s) older than {Days} days.", count, retainDays);
    }
}

public sealed class FeatureSettings
{
    public const string Section   = "Feature";

    /// <summary>
    /// Symbols to compute daily features for. Must default to empty: the configuration binder
    /// appends to a non-empty collection instead of replacing it.
    /// </summary>
    public string[] Symbols       { get; set; } = [];

    /// <summary>
    /// How often to recompute today's daily features. Nothing downstream needs it fresher
    /// than hourly; the trading signal comes from flow_bars_15m.
    /// </summary>
    public TimeSpan AggregationInterval { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Days of raw trades to keep before dropping the partition; 0 disables. Leaves a week to
    /// recompute flow_bars_15m from source if a bucket definition changes.
    /// </summary>
    public int RawTradeRetentionDays { get; set; } = 7;

    /// <summary>Throws rather than silently computing features for nothing.</summary>
    public void Validate()
    {
        if (Symbols.Length == 0)
            throw new InvalidOperationException(
                $"No symbols configured for feature aggregation. Set {Section}:Symbols to at least " +
                "one symbol, e.g. [\"SOLUSDT\"].");
    }
}
