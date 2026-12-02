using Microsoft.Extensions.Options;
using Npgsql;

namespace CryptoDecision.ProcessorService.Workers;

/// <summary>
/// Keeps flow_bars_15m current from the raw `trades` stream.
///
/// Trades arrive late (batched flushes, consumer lag, reconnect backfills), so every pass
/// recomputes a trailing window. upsert_flow_bars_15m replaces a bucket rather than adding
/// to it, so repeating that is safe.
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

        // Backfill first so a fresh or long-down deployment has a usable baseline at once.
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
        // Aligned to the bucket grid: a range starting mid-bucket would overwrite that bucket
        // with a partial slice of its own trades.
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
                // Non-fatal: the strategy abstains on stale bars. The log is what tells
                // "no signal" from "no data".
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
                // Day by day, matching the daily partitions, to avoid one long transaction
                // and a memory spike over the whole range.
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
    /// Floors a timestamp onto the 15-minute grid the buckets are keyed by.
    ///
    /// A deliberate copy of CryptoDecision.Shared.Signals.Buckets.FloorUtc (this project does
    /// not reference Shared). This one defines where buckets are WRITTEN, that one where they
    /// are READ — if they ever disagree every consumer is on a different grid. Change both.
    /// </summary>
    internal static DateTime FloorTo15Minutes(DateTime utc)
    {
        var quarter = TimeSpan.FromMinutes(15).Ticks;
        return new DateTime(utc.Ticks - utc.Ticks % quarter, DateTimeKind.Utc);
    }
}

public sealed class FlowBarSettings
{
    public const string Section = "FlowBars";

    /// <summary>
    /// Symbols to aggregate. Must default to empty: the configuration binder appends to a
    /// non-empty collection instead of replacing it.
    /// </summary>
    public string[] Symbols { get; set; } = [];

    /// <summary>
    /// Throws when nothing is configured: no buckets would ever be written, which downstream
    /// looks exactly like a quiet market.
    /// </summary>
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

    /// <summary>
    /// How far back each pass recomputes: wide enough for consumer lag and a short outage,
    /// narrow enough to stay a partition-pruned scan.
    /// </summary>
    public TimeSpan RecomputeWindow { get; set; } = TimeSpan.FromHours(2);

    /// <summary>
    /// Days of history to build on startup; 0 disables. Must exceed the strategy's lookback,
    /// or it abstains for lack of history after every deployment.
    /// </summary>
    public int BackfillDays { get; set; } = 30;
}
