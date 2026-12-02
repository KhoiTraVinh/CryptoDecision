using CryptoDecision.Shared.Signals;
using NpgsqlTypes;
using Npgsql;

namespace CryptoDecision.BotService.Infrastructure;

public interface IFlowBarRepository
{
    /// <summary>
    /// Per-venue 15-minute flow buckets, ascending, ending with the most recent closed bucket.
    /// </summary>
    Task<FlowBarSet> GetRecentAsync(string symbol, int bars, CancellationToken ct = default);

    /// <summary>Recent 1-minute candles, ascending, for volatility measurement.</summary>
    Task<IReadOnlyList<Candle>> GetRecentCandlesAsync(
        string symbol, int minutes, CancellationToken ct = default);

    /// <summary>
    /// Buy and sell notional over the rolling 15 minutes up to now, straight off raw trades.
    ///
    /// Everything else here refuses to read the open bucket, because a ratio from a partial
    /// bucket is noise. Size is different: volume already printed is real, and waiting for
    /// the bucket to close and settle can cost the whole event.
    /// </summary>
    Task<LiveBucketVolume> GetLiveBucketVolumeAsync(
        string symbol, CancellationToken ct = default);
}

/// <summary>Volume over a rolling window ending now.</summary>
/// <param name="BucketStart">Start of the window these totals cover.</param>
/// <param name="ElapsedMinutes">Window length in minutes.</param>
public sealed record LiveBucketVolume(
    DateTime BucketStart,
    decimal  BuyUsd,
    decimal  SellUsd,
    double   ElapsedMinutes,
    long     TradeCount = 0)
{
    public decimal TotalUsd => BuyUsd + SellUsd;

    /// <summary>
    /// Mean filled-trade size over the window, in USD; 0 when nothing traded. A tape flooded
    /// with small orders has a low mean even when the count is high.
    /// </summary>
    public decimal AvgTradeUsd => TradeCount > 0 ? TotalUsd / TradeCount : 0m;

    /// <summary>Imbalance in [-1, +1], defined as in <see cref="FlowBar.Ofi"/>.</summary>
    public double Ofi => TotalUsd > 0m
        ? (double)((BuyUsd - SellUsd) / TotalUsd)
        : 0.0;

    public static LiveBucketVolume Empty(DateTime bucketStart) =>
        new(bucketStart, 0m, 0m, 0.0);
}

/// <summary>The flow bars available for one decision, plus how current they are.</summary>
/// <param name="LatestBucket">
/// Start of the newest bucket found across all venues, or null when there are none.
/// </param>
public sealed record FlowBarSet(
    IReadOnlyDictionary<string, IReadOnlyList<FlowBar>> ByVenue,
    DateTime? LatestBucket)
{
    public static readonly FlowBarSet Empty =
        new(new Dictionary<string, IReadOnlyList<FlowBar>>(), null);

    public int VenueCount => ByVenue.Count;

    /// <summary>
    /// How far behind the clock the newest bucket is, so stale data can stop an entry.
    /// </summary>
    public TimeSpan Age(DateTime nowUtc) =>
        LatestBucket is { } latest ? nowUtc - latest.AddMinutes(15) : TimeSpan.MaxValue;
}

/// <summary>
/// Reads flow_bars_15m, trades and klines_1m for the live strategy. Fetches and shapes rows
/// only; all judgement lives in <see cref="CrossVenueFlowScorer"/>.
/// </summary>
public sealed class FlowBarRepository(NpgsqlDataSource dataSource) : IFlowBarRepository
{
    public async Task<FlowBarSet> GetRecentAsync(
        string symbol, int bars, CancellationToken ct = default)
    {
        // The newest N buckets per venue, not the last N × 15 minutes: a gap in history is
        // stepped over rather than forcing a wait for the window to refill (freshness is
        // guarded separately by FlowBarSet.Age). ROW_NUMBER per venue, because a flat LIMIT
        // would return mostly the busiest venue.
        const string sql = """
            SELECT exchange, bucket_start, buy_volume_usd, sell_volume_usd,
                   buy_count, sell_count, max_buy_usd, max_sell_usd, vwap
            FROM (
                SELECT *,
                       ROW_NUMBER() OVER (
                           PARTITION BY exchange ORDER BY bucket_start DESC) AS rn
                FROM flow_bars_15m
                WHERE symbol = @symbol
                  AND bucket_start < @openBucket
            ) ranked
            WHERE rn <= @bars
            ORDER BY exchange, bucket_start
            """;

        // The bucket in progress is excluded in SQL, so the row limit means N usable buckets.
        var openBucket = Buckets.FloorUtc(DateTime.UtcNow);

        var byVenue = new Dictionary<string, List<FlowBar>>(StringComparer.OrdinalIgnoreCase);
        DateTime? latest = null;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol", symbol);
        cmd.Parameters.AddWithValue("bars", bars);
        cmd.Parameters.AddWithValue("openBucket", new DateTimeOffset(
            DateTime.SpecifyKind(openBucket, DateTimeKind.Utc)));

        await using var r = await cmd.ExecuteReaderAsync(ct);

        while (await r.ReadAsync(ct))
        {
            var exchange = r.GetString(0);
            var bucket   = r.GetDateTime(1);

            if (!byVenue.TryGetValue(exchange, out var list))
                byVenue[exchange] = list = new List<FlowBar>();

            list.Add(new FlowBar(
                Exchange:      exchange,
                BucketStart:   bucket,
                BuyVolumeUsd:  r.GetDecimal(2),
                SellVolumeUsd: r.GetDecimal(3),
                BuyCount:      r.GetInt32(4),
                SellCount:     r.GetInt32(5),
                MaxBuyUsd:     r.GetDecimal(6),
                MaxSellUsd:    r.GetDecimal(7),
                Vwap:          r.GetDecimal(8)));

            if (latest is null || bucket > latest) latest = bucket;
        }

        if (byVenue.Count == 0) return FlowBarSet.Empty;

        var result = byVenue.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<FlowBar>)kv.Value,
            StringComparer.OrdinalIgnoreCase);

        return new FlowBarSet(result, latest);
    }

    public async Task<LiveBucketVolume> GetLiveBucketVolumeAsync(
        string symbol, CancellationToken ct = default)
    {
        // `NOT is_buyer_maker` is the taker buying — the same convention sql/017 uses for
        // flow_bars_15m, so live and settled readings agree on sides. All venues, matching
        // how settled buckets are summed.
        //
        // A rolling 15 minutes, not the aligned bucket: an aligned window forgets a spike
        // the moment the bucket rolls. Fifteen minutes is the width the thresholds were
        // calibrated on.
        const string sql = """
            SELECT COALESCE(SUM(quote_qty) FILTER (WHERE NOT is_buyer_maker), 0),
                   COALESCE(SUM(quote_qty) FILTER (WHERE     is_buyer_maker), 0),
                   COUNT(*)
            FROM trades
            WHERE symbol = @symbol
              AND trade_time >= @since
            """;

        var now   = DateTime.UtcNow;
        var since = now.AddMinutes(-15);

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol", symbol);
        cmd.Parameters.AddWithValue("since",  NpgsqlDbType.TimestampTz, since);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return LiveBucketVolume.Empty(since);

        return new LiveBucketVolume(
            BucketStart:    since,
            BuyUsd:         r.GetDecimal(0),
            SellUsd:        r.GetDecimal(1),
            ElapsedMinutes: 15.0,
            TradeCount:     r.GetInt64(2));
    }

    public async Task<IReadOnlyList<Candle>> GetRecentCandlesAsync(
        string symbol, int minutes, CancellationToken ct = default)
    {
        const string sql = """
            SELECT open_time, open_price, high_price, low_price, close_price
            FROM klines_1m
            WHERE symbol = @symbol
              AND open_time >= @from
            ORDER BY open_time
            """;

        var from = DateTime.UtcNow.AddMinutes(-minutes);
        var candles = new List<Candle>();

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol", symbol);
        cmd.Parameters.AddWithValue("from", new DateTimeOffset(
            DateTime.SpecifyKind(from, DateTimeKind.Utc)));

        await using var r = await cmd.ExecuteReaderAsync(ct);

        while (await r.ReadAsync(ct))
            candles.Add(new Candle(
                r.GetDateTime(0), r.GetDecimal(1), r.GetDecimal(2),
                r.GetDecimal(3), r.GetDecimal(4)));

        return candles;
    }
}
