using Npgsql;
using NpgsqlTypes;

namespace CryptoDecision.Shared.Signals;

/// <summary>One actionable signal, as it was when the strategy proposed it.</summary>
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
    /// <summary>
    /// Below this many decided signals (and seven days of span), statistics describe one
    /// market regime rather than the rule. A floor, not a target.
    /// </summary>
    public const int MinimumForStatistics = 200;

    public bool Sufficient => Decided >= MinimumForStatistics
                              && First is not null && Last is not null
                              && (Last.Value - First.Value) >= TimeSpan.FromDays(7);
}

/// <summary>
/// Reads and writes signal_outcomes: every signal the strategy made and what the market did
/// next. Every method is safe to call twice — writes are idempotent on the natural key, and
/// labelling only moves a row from unresolved to resolved.
/// </summary>
public sealed class SignalOutcomeRepository(NpgsqlDataSource dataSource)
{
    /// <summary>The 15-minute decision bucket a timestamp falls in.</summary>
    public static DateTime BucketOf(DateTime utc) =>
        Buckets.FloorUtc(utc);

    // ── Write path (BotService) ───────────────────────────────────────────────

    /// <summary>
    /// Records an actionable signal, or returns the id already recorded for this bucket.
    /// The strategy re-proposes the same bucket every cycle until the next bar closes, so
    /// ON CONFLICT DO NOTHING keeps the first proposal.
    /// </summary>
    public async Task<long?> RecordSignalAsync(SignalRecord r, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO signal_outcomes (
                symbol, side, strategy, bucket_start, signal_at,
                aggregate_z, aggregate_ofi, agreeing_venues, participating_venues,
                excluded_venues, dispersion_bps, atr_pct, signal_price,
                stop_pct, target_pct, reward_risk, venue_votes, trigger_value)
            VALUES (
                @symbol, @side, @strategy, @bucket, @signalAt,
                @z, @ofi, @agree, @part,
                @excluded, @disp, @atr, @price,
                @stopPct, @targetPct, @rr, @votes, @trigger)
            ON CONFLICT (symbol, side, bucket_start, strategy) DO NOTHING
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
            cmd.Parameters.AddWithValue("z",        (decimal)flow.AggregateZ);
            cmd.Parameters.AddWithValue("ofi",      (decimal)flow.AggregateOfi);
            cmd.Parameters.AddWithValue("agree",    (short)flow.AgreeingVenues);
            cmd.Parameters.AddWithValue("part",     (short)flow.ParticipatingVenues);
            // NULL, not 0: no current rule scores venues, so "excluded" was never measured.
            cmd.Parameters.AddWithValue("excluded", DBNull.Value);
            cmd.Parameters.AddWithValue("disp",     (decimal)flow.DispersionBps);
            cmd.Parameters.AddWithValue("atr",      (decimal)geo.AtrPctUsed);
            cmd.Parameters.AddWithValue("price",    r.SignalPrice);
            cmd.Parameters.AddWithValue("stopPct",  geo.StopPct);
            cmd.Parameters.AddWithValue("targetPct", geo.TargetPct);
            cmd.Parameters.AddWithValue("rr",       geo.RewardRisk);
            // 0 is written as NULL: no rule fires at zero strength, so 0 means "not recorded".
            cmd.Parameters.AddWithValue("trigger",
                flow.TriggerValue != 0.0 ? (decimal)flow.TriggerValue : (object)DBNull.Value);
            // NULL: no current rule produces a per-venue breakdown.
            cmd.Parameters.Add(new NpgsqlParameter("votes", NpgsqlDbType.Jsonb)
            {
                Value = DBNull.Value,
            });

            if (await cmd.ExecuteScalarAsync(ct) is long inserted) return inserted;
        }

        // Conflict: the bucket is already recorded; return the existing id.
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

    /// <summary>
    /// Links the signal to the trade it became. Only filled entries get one, so "signalled
    /// but never placed" stays visible as its own state.
    /// </summary>
    public async Task AttachTradeAsync(long id, long botTradeId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(
            "UPDATE signal_outcomes SET bot_trade_id = @trade WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id",    id);
        cmd.Parameters.AddWithValue("trade", botTradeId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ── Label path ────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves every unlabelled signal whose horizon has passed, from the tick stream, in
    /// one statement. Resolved rows are only revisited when <paramref name="labelVersion"/>
    /// is raised.
    ///
    ///   • Entry is the first OKX print at or after the signal (the venue the bot trades).
    ///   • Stop and target are the strategy's own percentages from the row.
    ///   • Both levels are searched independently on ticks; the earlier hit wins.
    ///   • Nothing after <paramref name="horizonMinutes"/> counts — the hold limit would
    ///     have closed the position. The limit is passed in so it cannot drift.
    ///   • A signal whose ticks aged out of retention is EXPIRED, not TIMEOUT.
    /// </summary>
    public async Task<int> LabelAsync(
        string symbol, int horizonMinutes, int labelVersion = 1, CancellationToken ct = default)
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
                    -- Where the position stood when the clock ran out, for the R of a
                    -- timeout. A timeout is not zero: it is whatever the trade was
                    -- worth when the hold limit closed it.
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
        // A backfill's first pass can have thousands of rows to resolve against millions of ticks.
        cmd.CommandTimeout = 300;

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // ── Read path ─────────────────────────────────────────────────────────────

    /// <summary>
    /// How much labelled evidence exists, so a caller can say "not enough yet" instead of
    /// quoting a win rate from five trades.
    /// </summary>
    public async Task<OutcomeCoverage> GetCoverageAsync(
        string symbol, CancellationToken ct = default)
    {
        const string sql = """
            SELECT COUNT(*) FILTER (WHERE outcome IN ('WIN', 'LOSS', 'TIMEOUT')),
                   COUNT(*) FILTER (WHERE outcome IS NULL OR outcome = 'PENDING'),
                   MIN(signal_at) FILTER (WHERE outcome IN ('WIN', 'LOSS', 'TIMEOUT')),
                   MAX(signal_at) FILTER (WHERE outcome IN ('WIN', 'LOSS', 'TIMEOUT'))
            FROM signal_outcomes WHERE symbol = @symbol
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
