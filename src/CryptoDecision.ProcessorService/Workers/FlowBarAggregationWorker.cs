using Microsoft.Extensions.Options;
using Npgsql;

namespace CryptoDecision.ProcessorService.Workers;

/// <summary>
/// Keeps flow_bars_15m current from raw trades. Trades arrive late, so each pass recomputes
/// a trailing window; the upsert replaces buckets, so repeats are safe.
/// </summary>
public sealed class FlowBarAggregationWorker(
    NpgsqlDataSource dataSource,
    IOptions<FlowBarSettings> settings,
    ILogger<FlowBarAggregationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = settings.Value;

        logger.LogInformation(
            "FlowBarAggregationWorker starting — symbols [{Symbols}], every {Interval}, " +
            "recomputing the trailing {Lookback}",
            string.Join(", ", cfg.Symbols), cfg.Interval, cfg.RecomputeWindow);

        await BackfillAsync(cfg, stoppingToken);

        using var timer = new PeriodicTimer(cfg.Interval);

        do
        {
            await RunCycleAsync(cfg, stoppingToken);
        }
        while (!stoppingToken.IsCancellationRequested
               && await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunCycleAsync(FlowBarSettings cfg, CancellationToken ct)
    {
        // Grid-aligned: a mid-bucket start would overwrite that bucket with a partial slice.
        var to   = FloorTo15Minutes(DateTime.UtcNow).AddMinutes(15);
        var from = to - cfg.RecomputeWindow;

        foreach (var symbol in cfg.Symbols)
        {
            try
            {
                var rows = await UpsertAsync(symbol, from, to, ct);
                logger.LogDebug(
                    "flow_bars_15m: {Rows} bucket(s) written for {Symbol} over {From:HH:mm}-{To:HH:mm}",
                    rows, symbol, from, to);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Non-fatal: the strategy abstains on stale bars.
                logger.LogError(ex,
                    "flow_bars_15m aggregation failed for {Symbol} over {From}-{To}. The strategy " +
                    "will abstain rather than read a stale baseline.", symbol, from, to);
            }
        }
    }

    private async Task BackfillAsync(FlowBarSettings cfg, CancellationToken ct)
    {
        if (cfg.BackfillDays <= 0) return;

        var to   = FloorTo15Minutes(DateTime.UtcNow).AddMinutes(15);
        var from = to.AddDays(-cfg.BackfillDays);

        foreach (var symbol in cfg.Symbols)
        {
            try
            {
                // Day by day, matching the partitions, to avoid one long transaction.
                var written = 0L;

                for (var day = from.Date; day < to; day = day.AddDays(1))
                {
                    var dayEnd = day.AddDays(1);
                    if (dayEnd > to) dayEnd = to;

                    written += await UpsertAsync(symbol, day, dayEnd, ct);
                }

                logger.LogInformation(
                    "flow_bars_15m backfill complete for {Symbol}: {Rows} bucket(s) over the last " +
                    "{Days} day(s).", symbol, written, cfg.BackfillDays);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "flow_bars_15m backfill failed for {Symbol}. Live aggregation will still run, " +
                    "but the trailing baseline will be short until enough buckets accumulate — the " +
                    "strategy abstains while that is true.", symbol);
            }
        }
    }

    private async Task<long> UpsertAsync(
        string symbol, DateTime from, DateTime to, CancellationToken ct)
    {
        const string sql = "SELECT upsert_flow_bars_15m(@symbol, @from, @to)";

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);

        cmd.Parameters.AddWithValue("symbol", symbol);
        cmd.Parameters.AddWithValue("from", new DateTimeOffset(
            DateTime.SpecifyKind(from, DateTimeKind.Utc)));
        cmd.Parameters.AddWithValue("to", new DateTimeOffset(
            DateTime.SpecifyKind(to, DateTimeKind.Utc)));

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is int i ? i : 0L;
    }

    /// <summary>
    /// Floors onto the 15-minute bucket grid. A deliberate copy of Shared's Buckets.FloorUtc
    /// (this project does not reference Shared); change both together.
    /// </summary>
    private static DateTime FloorTo15Minutes(DateTime utc)
    {
        var quarter = TimeSpan.FromMinutes(15).Ticks;
        return new DateTime(utc.Ticks - utc.Ticks % quarter, DateTimeKind.Utc);
    }
}

public sealed class FlowBarSettings
{
    public const string Section = "FlowBars";

    /// <summary>
    /// Symbols to aggregate. Perp trades have their own symbol (SOLUSDT_PERP), so their buckets
    /// never mix with spot. Empty by default because the binder appends to defaults.
    /// </summary>
    public string[] Symbols { get; set; } = [];

    /// <summary>Throws when no symbols are configured, which would otherwise look like a quiet market.</summary>
    public void Validate()
    {
        if (Symbols.Length == 0)
            throw new InvalidOperationException(
                $"No symbols configured for flow-bar aggregation. Set {Section}:Symbols to at " +
                "least one symbol, e.g. [\"SOLUSDT\"]. Without it flow_bars_15m is never written " +
                "and the strategy abstains forever with nothing reporting why.");
    }

    /// <summary>How often to fold new and late trades into the buckets.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How far back each pass recomputes; covers consumer lag and short outages.</summary>
    public TimeSpan RecomputeWindow { get; set; } = TimeSpan.FromHours(2);

    /// <summary>
    /// Days rebuilt from raw trades on every startup; 0 disables. Must exceed the strategy's
    /// 7-day baseline; older buckets are already stored.
    /// </summary>
    public int BackfillDays { get; set; } = 8;
}
