using CryptoDecision.Shared.Signals;
using NpgsqlTypes;
using Npgsql;

namespace CryptoDecision.BotService.Infrastructure;

public interface IFlowBarRepository
{
    /// <summary>Per-venue 15-minute flow buckets, ascending, up to the latest closed bucket.</summary>
    Task<FlowBarSet> GetRecentAsync(string symbol, int bars, CancellationToken ct = default);

    /// <summary>Recent 1-minute candles, ascending, for volatility measurement.</summary>
    Task<IReadOnlyList<Candle>> GetRecentCandlesAsync(
        string symbol, int minutes, CancellationToken ct = default);

    /// <summary>15-minute taker volume and short-window trade counts over <paramref name="venues"/>, off raw trades.</summary>
    Task<LiveFlow> GetLiveFlowAsync(string symbol, int countWindowMinutes, string[] venues, CancellationToken ct = default);

    /// <summary>Median trades per 15-minute bucket over 7 days across <paramref name="venues"/>; null until enough history.</summary>
    Task<double?> GetTradeCountBaselineAsync(string symbol, string[] venues, CancellationToken ct = default);
}

/// <summary>Taker volume over the last 15 minutes and taker trade counts over the count window.</summary>
public sealed record LiveFlow(
    decimal BuyUsd, decimal SellUsd, long BuyCount, long SellCount,
    decimal BinanceSpotUsd = 0m, decimal BinancePerpUsd = 0m)
{
    public decimal TotalUsd   => BuyUsd + SellUsd;
    public long    TotalCount => BuyCount + SellCount;

    /// <summary>Binance perp over Binance spot volume, 15 minutes; null without both.</summary>
    public double? PerpSpotRatio => BinanceSpotUsd > 0m && BinancePerpUsd > 0m
        ? (double)(BinancePerpUsd / BinanceSpotUsd) : null;
}

/// <summary>The flow bars for one decision, plus the newest bucket start across venues.</summary>
public sealed record FlowBarSet(
    IReadOnlyDictionary<string, IReadOnlyList<FlowBar>> ByVenue,
    DateTime? LatestBucket)
{
    public static readonly FlowBarSet Empty =
        new(new Dictionary<string, IReadOnlyList<FlowBar>>(), null);

    public int VenueCount => ByVenue.Count;

    /// <summary>How far behind the clock the newest bucket is.</summary>
    public TimeSpan Age(DateTime nowUtc) =>
        LatestBucket is { } latest ? nowUtc - latest.AddMinutes(15) : TimeSpan.MaxValue;
}

/// <summary>
/// Reads flow_bars_15m, trades and klines_1m for the live strategy; no judgement here.
/// </summary>
public sealed class FlowBarRepository(NpgsqlDataSource dataSource) : IFlowBarRepository
{
    public async Task<FlowBarSet> GetRecentAsync(
        string symbol, int bars, CancellationToken ct = default)
    {
        // Newest N buckets per venue (gaps stepped over; freshness is FlowBarSet.Age).
        // ROW_NUMBER per venue, since a flat LIMIT would favour the busiest venue.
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

        // Excluded in SQL, so the row limit means N closed buckets.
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

    public async Task<LiveFlow> GetLiveFlowAsync(string symbol, int countWindowMinutes, string[] venues, CancellationToken ct = default)
    {
        // NOT is_buyer_maker = taker buy, as in flow_bars_15m. Perp trades sit under their
        // own symbol (SOLUSDT_PERP) and are only read for the perp/spot ratio.
        const string sql = """
            SELECT COALESCE(SUM(quote_qty) FILTER (WHERE symbol = @symbol AND exchange = ANY(@venues) AND NOT is_buyer_maker), 0),
                   COALESCE(SUM(quote_qty) FILTER (WHERE symbol = @symbol AND exchange = ANY(@venues) AND     is_buyer_maker), 0),
                   COUNT(*) FILTER (WHERE symbol = @symbol AND exchange = ANY(@venues) AND NOT is_buyer_maker AND trade_time >= @countSince),
                   COUNT(*) FILTER (WHERE symbol = @symbol AND exchange = ANY(@venues) AND     is_buyer_maker AND trade_time >= @countSince),
                   COALESCE(SUM(quote_qty) FILTER (WHERE symbol = @symbol AND exchange = 'BINANCE'), 0),
                   COALESCE(SUM(quote_qty) FILTER (WHERE symbol = @perp), 0)
            FROM trades
            WHERE symbol IN (@symbol, @perp) AND trade_time >= @since
            """;

        var now = DateTime.UtcNow;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol",     symbol);
        cmd.Parameters.AddWithValue("perp",       symbol + PerpSuffix);
        cmd.Parameters.AddWithValue("venues",     venues);
        cmd.Parameters.AddWithValue("since",      NpgsqlDbType.TimestampTz, now.AddMinutes(-15));
        cmd.Parameters.AddWithValue("countSince", NpgsqlDbType.TimestampTz, now.AddMinutes(-countWindowMinutes));

        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new LiveFlow(r.GetDecimal(0), r.GetDecimal(1), r.GetInt64(2), r.GetInt64(3), r.GetDecimal(4), r.GetDecimal(5))
            : new LiveFlow(0m, 0m, 0, 0);
    }

    /// <summary>Suffix ingestion gives perp trades (BinancePerp:SymbolSuffix).</summary>
    private const string PerpSuffix = "_PERP";

    public async Task<double?> GetTradeCountBaselineAsync(string symbol, string[] venues, CancellationToken ct = default)
    {
        // Only buckets where every listed venue reported; a missing one would drag the baseline low.
        const string sql = """
            WITH b AS (
                SELECT bucket_start, SUM(buy_count + sell_count) AS trades, COUNT(*) AS venues
                FROM flow_bars_15m
                WHERE symbol = @symbol AND exchange = ANY(@venues)
                  AND bucket_start >= now() - interval '7 days'
                GROUP BY bucket_start
            )
            SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY trades), COUNT(*)
            FROM b
            WHERE venues = cardinality(@venues)
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol", symbol);
        cmd.Parameters.AddWithValue("venues", venues);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.IsDBNull(0)) return null;

        return r.GetInt64(1) >= MinBaselineBuckets ? r.GetDouble(0) : null;
    }

    private const int MinBaselineBuckets = 192; // two days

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
