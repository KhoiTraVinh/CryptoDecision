using Npgsql;
using NpgsqlTypes;

namespace CryptoDecision.Shared.Signals;

/// <summary>One signal, actionable or refused by a filter, as it was when the trigger fired.</summary>
public sealed record SignalRecord(
    string       Symbol,
    string       Side,
    string       Strategy,
    DateTime     BucketStart,
    DateTime     SignalAt,
    FlowVerdict  Flow,
    StopGeometry Geometry,
    decimal      SignalPrice);

/// <summary>How much of the table is labelled, and over what span.</summary>
public sealed record OutcomeCoverage(int Decided, int Pending, DateTime? First, DateTime? Last)
{
    /// <summary>Below this many decided signals (or seven days), statistics describe one regime.</summary>
    public const int MinimumForStatistics = 200;

    public bool Sufficient => Decided >= MinimumForStatistics
                              && First is not null && Last is not null
                              && (Last.Value - First.Value) >= TimeSpan.FromDays(7);
}

/// <summary>
/// Reads and writes signal_outcomes: every signal and what the market did next. All methods
/// are idempotent.
/// </summary>
public sealed class SignalOutcomeRepository(NpgsqlDataSource dataSource)
{
    /// <summary>The 15-minute decision bucket a timestamp falls in.</summary>
    public static DateTime BucketOf(DateTime utc) =>
        Buckets.FloorUtc(utc);

    /// <summary>
    /// Records a signal, or returns the id already recorded for this bucket. The first proposal
    /// in a bucket wins, except that an actionable one replaces one a filter refused.
    /// </summary>
    public async Task<long?> RecordSignalAsync(SignalRecord r, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO signal_outcomes (
                symbol, side, strategy, bucket_start, signal_at,
                aggregate_ofi, participating_venues, atr_pct, signal_price,
                stop_pct, target_pct, reward_risk, trigger_value,
                perp_spot_ratio, refused_by)
            VALUES (
                @symbol, @side, @strategy, @bucket, @signalAt,
                @ofi, @part, @atr, @price,
                @stopPct, @targetPct, @rr, @trigger,
                @perpSpot, @refusedBy)
            ON CONFLICT (symbol, side, bucket_start, strategy) DO UPDATE SET
                signal_at            = EXCLUDED.signal_at,
                aggregate_ofi        = EXCLUDED.aggregate_ofi,
                participating_venues = EXCLUDED.participating_venues,
                atr_pct              = EXCLUDED.atr_pct,
                signal_price         = EXCLUDED.signal_price,
                stop_pct             = EXCLUDED.stop_pct,
                target_pct           = EXCLUDED.target_pct,
                reward_risk          = EXCLUDED.reward_risk,
                trigger_value        = EXCLUDED.trigger_value,
                perp_spot_ratio      = EXCLUDED.perp_spot_ratio,
                refused_by           = NULL,
                outcome              = NULL
            WHERE signal_outcomes.refused_by IS NOT NULL AND EXCLUDED.refused_by IS NULL
            RETURNING id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using (var cmd = new NpgsqlCommand(sql, conn))
        {
            var flow = r.Flow;
            var geo  = r.Geometry;

            cmd.Parameters.AddWithValue("symbol",   r.Symbol);
            cmd.Parameters.AddWithValue("side",     r.Side);
            cmd.Parameters.AddWithValue("strategy", r.Strategy);
            cmd.Parameters.AddWithValue("bucket",   r.BucketStart);
            cmd.Parameters.AddWithValue("signalAt", r.SignalAt);
            cmd.Parameters.AddWithValue("ofi",      (decimal)flow.Ofi);
            cmd.Parameters.AddWithValue("part",     (short)flow.Venues);
            cmd.Parameters.AddWithValue("atr",      (decimal)geo.AtrPctUsed);
            cmd.Parameters.AddWithValue("price",    r.SignalPrice);
            cmd.Parameters.AddWithValue("stopPct",  geo.StopPct);
            cmd.Parameters.AddWithValue("targetPct", geo.TargetPct);
            cmd.Parameters.AddWithValue("rr",       geo.RewardRisk);
            // 0 means "not recorded": no trigger fires at zero strength.
            cmd.Parameters.AddWithValue("trigger",
                flow.TriggerValue != 0.0 ? (decimal)flow.TriggerValue : DBNull.Value);
            cmd.Parameters.AddWithValue("perpSpot",
                flow.PerpSpotRatio is { } ratio ? (decimal)ratio : DBNull.Value);
            cmd.Parameters.AddWithValue("refusedBy", NpgsqlDbType.Text,
                flow.IsFilteredSignal ? flow.AbstainCode : DBNull.Value);

            if (await cmd.ExecuteScalarAsync(ct) is long inserted) return inserted;
        }

        const string existing = """
            SELECT id FROM signal_outcomes
            WHERE symbol = @symbol AND side = @side AND strategy = @strategy
              AND bucket_start = @bucket
            """;

        await using var find = new NpgsqlCommand(existing, conn);
        find.Parameters.AddWithValue("symbol",   r.Symbol);
        find.Parameters.AddWithValue("side",     r.Side);
        find.Parameters.AddWithValue("strategy", r.Strategy);
        find.Parameters.AddWithValue("bucket",   r.BucketStart);

        return await find.ExecuteScalarAsync(ct) as long?;
    }

    /// <summary>Links the signal to the trade it became (filled entries only).</summary>
    public async Task AttachTradeAsync(long id, long botTradeId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(
            "UPDATE signal_outcomes SET bot_trade_id = @trade WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id",    id);
        cmd.Parameters.AddWithValue("trade", botTradeId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Labels every unresolved signal from OKX ticks: entry at the first print after the
    /// signal, earlier of stop/target wins, nothing past the hold horizon counts.
    /// Resolved rows are revisited only when <paramref name="labelVersion"/> is raised.
    /// </summary>
    public async Task<int> LabelAsync(
        string symbol, int horizonMinutes, int labelVersion, CancellationToken ct = default)
    {
        const string sql = """
            WITH bounds AS (
                SELECT min(trade_time) AS first_tick, max(trade_time) AS last_tick
                FROM trades WHERE symbol = @symbol AND exchange = 'OKX'
            ),
            candidates AS (
                SELECT s.id, s.side, s.signal_at, s.stop_pct, s.target_pct,
                       b.first_tick, b.last_tick
                FROM signal_outcomes s CROSS JOIN bounds b
                WHERE s.symbol = @symbol
                  AND (s.outcome IS NULL OR s.outcome = 'PENDING'
                       OR s.label_version < @version)
            ),
            entered AS (
                SELECT c.*,
                       (SELECT t.price FROM trades t
                        WHERE t.symbol = @symbol AND t.exchange = 'OKX'
                          AND t.trade_time >= c.signal_at
                        ORDER BY t.trade_time ASC LIMIT 1) AS entry_price
                FROM candidates c
            ),
            levelled AS (
                SELECT e.*,
                       CASE WHEN side = 'LONG' THEN entry_price * (1 - stop_pct)
                            ELSE entry_price * (1 + stop_pct) END AS stop_price,
                       CASE WHEN side = 'LONG' THEN entry_price * (1 + target_pct)
                            ELSE entry_price * (1 - target_pct) END AS target_price
                FROM entered e
            ),
            resolved AS (
                SELECT l.*,
                    (SELECT t.trade_time FROM trades t
                     WHERE t.symbol = @symbol AND t.exchange = 'OKX'
                       AND t.trade_time > l.signal_at
                       AND t.trade_time <= l.signal_at + make_interval(mins => @horizon)
                       AND ((l.side = 'LONG'  AND t.price <= l.stop_price)
                         OR (l.side = 'SHORT' AND t.price >= l.stop_price))
                     ORDER BY t.trade_time ASC LIMIT 1) AS stop_at,
                    (SELECT t.trade_time FROM trades t
                     WHERE t.symbol = @symbol AND t.exchange = 'OKX'
                       AND t.trade_time > l.signal_at
                       AND t.trade_time <= l.signal_at + make_interval(mins => @horizon)
                       AND ((l.side = 'LONG'  AND t.price >= l.target_price)
                         OR (l.side = 'SHORT' AND t.price <= l.target_price))
                     ORDER BY t.trade_time ASC LIMIT 1) AS target_at,
                    -- Price at the horizon, for the R of a timeout.
                    (SELECT t.price FROM trades t
                     WHERE t.symbol = @symbol AND t.exchange = 'OKX'
                       AND t.trade_time <= l.signal_at + make_interval(mins => @horizon)
                     ORDER BY t.trade_time DESC LIMIT 1) AS horizon_price
                FROM levelled l
            ),
            verdict AS (
                SELECT r.*,
                    CASE
                        WHEN r.entry_price IS NULL AND r.signal_at < r.first_tick THEN 'EXPIRED'
                        WHEN r.entry_price IS NULL                                THEN 'NO_TICKS'
                        WHEN r.target_at IS NOT NULL
                             AND (r.stop_at IS NULL OR r.target_at < r.stop_at)    THEN 'WIN'
                        WHEN r.stop_at IS NOT NULL                                 THEN 'LOSS'
                        WHEN r.last_tick < r.signal_at + make_interval(mins => @horizon)
                                                                                   THEN 'PENDING'
                        ELSE 'TIMEOUT'
                    END AS result
                FROM resolved r
            )
            UPDATE signal_outcomes s
            SET entry_price        = v.entry_price,
                stop_price         = v.stop_price,
                target_price       = v.target_price,
                stop_hit_at        = v.stop_at,
                target_hit_at      = v.target_at,
                outcome            = v.result,
                outcome_r          = CASE v.result
                    WHEN 'WIN'  THEN  ROUND(v.target_pct / NULLIF(v.stop_pct, 0), 4)
                    WHEN 'LOSS' THEN -1.0
                    WHEN 'TIMEOUT' THEN ROUND(
                        CASE WHEN v.side = 'LONG'
                             THEN (v.horizon_price - v.entry_price) / NULLIF(v.entry_price, 0)
                             ELSE (v.entry_price - v.horizon_price) / NULLIF(v.entry_price, 0)
                        END / NULLIF(v.stop_pct, 0), 4)
                    ELSE NULL END,
                minutes_to_outcome = CASE
                    WHEN v.result IN ('WIN', 'LOSS')
                    THEN CEIL(EXTRACT(epoch FROM (
                        LEAST(COALESCE(v.stop_at, 'infinity'::timestamptz),
                              COALESCE(v.target_at, 'infinity'::timestamptz)) - v.signal_at)) / 60)
                    ELSE NULL END,
                horizon_minutes    = @horizon,
                label_version      = @version,
                labeled_at         = NOW()
            FROM verdict v
            WHERE s.id = v.id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol",  symbol);
        cmd.Parameters.AddWithValue("horizon", horizonMinutes);
        cmd.Parameters.AddWithValue("version", (short)labelVersion);
        // A backfill can resolve thousands of rows against millions of ticks.
        cmd.CommandTimeout = 300;

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>How much labelled evidence exists for a symbol, counting only signals the rule allowed.</summary>
    public async Task<OutcomeCoverage> GetCoverageAsync(
        string symbol, CancellationToken ct = default)
    {
        const string sql = """
            SELECT COUNT(*) FILTER (WHERE outcome IN ('WIN', 'LOSS', 'TIMEOUT')),
                   COUNT(*) FILTER (WHERE outcome IS NULL OR outcome = 'PENDING'),
                   MIN(signal_at) FILTER (WHERE outcome IN ('WIN', 'LOSS', 'TIMEOUT')),
                   MAX(signal_at) FILTER (WHERE outcome IN ('WIN', 'LOSS', 'TIMEOUT'))
            FROM signal_outcomes WHERE symbol = @symbol AND refused_by IS NULL
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("symbol", symbol);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return new OutcomeCoverage(0, 0, null, null);

        return new OutcomeCoverage(
            (int)r.GetInt64(0),
            (int)r.GetInt64(1),
            r.IsDBNull(2) ? null : r.GetDateTime(2),
            r.IsDBNull(3) ? null : r.GetDateTime(3));
    }
}
