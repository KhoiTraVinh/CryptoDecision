using CryptoDecision.Shared.Signals;
using NpgsqlTypes;
using Npgsql;

namespace CryptoDecision.BotService.Infrastructure;

public interface IFlowBarRepository
{
    /// <summary>Which venues have closed 15-minute flow buckets, and how recent the newest is.</summary>
    Task<FlowCoverage> GetCoverageAsync(string symbol, CancellationToken ct = default);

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

/// <summary>Venues with closed flow buckets, plus the newest bucket start across them.</summary>
public sealed record FlowCoverage(int VenueCount, DateTime? LatestBucket)
{
    /// <summary>How far behind the clock the newest bucket is.</summary>
    public TimeSpan Age(DateTime nowUtc) =>
        LatestBucket is { } latest ? nowUtc - latest.AddMinutes(15) : TimeSpan.MaxValue;
}

/// <summary>
/// Reads flow_bars_15m, trades and klines_1m for the live strategy; no judgement here.
/// </summary>
public sealed class FlowBarRepository(NpgsqlDataSource dataSource) : IFlowBarRepository
{
    public async Task<FlowCoverage> GetCoverageAsync(string symbol, CancellationToken ct = default)
    {
        // The open bucket is still filling, so only closed ones count.
        const string sql = """
            SELECT COUNT(DISTINCT exchange), MAX(bucket_start)
            FROM flow_bars_15m
            WHERE symbol = @symbol
              AND bucket_start < @openBucket
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol", symbol);
        cmd.Parameters.AddWithValue("openBucket", NpgsqlDbType.TimestampTz, Buckets.FloorUtc(DateTime.UtcNow));

        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);   // an aggregate always returns one row

        return new FlowCoverage((int)r.GetInt64(0), r.IsDBNull(1) ? null : r.GetDateTime(1));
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
