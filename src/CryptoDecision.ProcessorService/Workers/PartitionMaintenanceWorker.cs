using CryptoDecision.ProcessorService.Persistence;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CryptoDecision.ProcessorService.Workers;

/// <summary>
/// Trade-partition lifecycle: creates the next two days' partitions ahead of time and drops
/// partitions past the raw-trade retention window. Runs once at startup, then on a timer.
/// </summary>
public sealed class PartitionMaintenanceWorker(
    DatabaseInitializer dbInit,
    NpgsqlDataSource dataSource,
    IOptions<PartitionSettings> settings,
    ILogger<PartitionMaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Once at startup, to catch up if the service was down.
        await RunCycleAsync(stoppingToken);

        using var timer = new PeriodicTimer(settings.Value.MaintenanceInterval);
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            await RunCycleAsync(stoppingToken);
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await dbInit.EnsureDailyPartitionAsync(conn, DateTime.UtcNow.Date.AddDays(1), ct);
            await dbInit.EnsureDailyPartitionAsync(conn, DateTime.UtcNow.Date.AddDays(2), ct);

            await DropExpiredPartitionsAsync(conn, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

public sealed class PartitionSettings
{
    public const string Section = "Partitions";

    /// <summary>How often partitions are created ahead and expired ones dropped.</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Days of raw trades to keep before dropping the partition; 0 disables. Leaves a week to
    /// recompute flow_bars_15m from source if a bucket definition changes.
    /// </summary>
    public int RawTradeRetentionDays { get; set; } = 7;
}
