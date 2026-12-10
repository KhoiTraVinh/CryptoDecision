using CryptoDecision.ProcessorService.Persistence;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CryptoDecision.ProcessorService.Workers;

/// <summary>Creates the next two days' trade partitions and drops those past retention.</summary>
public sealed class PartitionMaintenanceWorker(
    DatabaseInitializer dbInit,
    NpgsqlDataSource dataSource,
    IOptions<PartitionSettings> settings,
    ILogger<PartitionMaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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

    /// <summary>Drops trade partitions past retention; flow_bars_15m is what is kept forever.</summary>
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

    /// <summary>Days of raw trades to keep; 0 disables. A week allows recomputing flow_bars_15m.</summary>
    public int RawTradeRetentionDays { get; set; } = 7;
}
