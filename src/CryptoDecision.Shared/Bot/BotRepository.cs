using Npgsql;
using NpgsqlTypes;

namespace CryptoDecision.Shared.Bot;

/// <summary>Persists one account's paper and live trades to bot_trades.</summary>
public sealed class BotRepository(NpgsqlDataSource dataSource, BotAccount account)
{
    /// <summary>
    /// Attaches the strategy's reasoning to a just-opened trade. The caller swallows a
    /// failure: this write must never cost a position.
    /// </summary>
    public async Task RecordEntryEvidenceAsync(
        long tradeId, decimal? composite, string? rationale,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_trades
            SET entry_composite  = @composite,
                entry_rationale  = @rationale
            WHERE id = @id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", tradeId);
        cmd.Parameters.AddWithValue("composite",
            composite.HasValue ? composite.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("rationale",
            string.IsNullOrWhiteSpace(rationale) ? DBNull.Value : rationale);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Attaches the exit geometry to a just-opened trade. Throws unless exactly one row
    /// changed: exit evaluation reads these levels, and without them the position falls back
    /// to the configured percentages, so the caller must know.
    /// </summary>
    public async Task RecordEntryGeometryAsync(
        long tradeId,
        decimal stopPrice,
        decimal targetPrice,
        decimal atrPct,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_trades
            SET stop_price       = @stop,
                target_price     = @target,
                atr_pct_at_entry = @atr
            WHERE id = @id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id",      tradeId);
        cmd.Parameters.AddWithValue("stop",    NpgsqlDbType.Numeric, stopPrice);
        cmd.Parameters.AddWithValue("target",  NpgsqlDbType.Numeric, targetPrice);
        cmd.Parameters.AddWithValue("atr",     NpgsqlDbType.Numeric, atrPct);

        var rows = await cmd.ExecuteNonQueryAsync(ct);

        if (rows != 1)
            throw new InvalidOperationException(
                $"Expected to set exit geometry on exactly one row for trade {tradeId}, " +
                $"but {rows} were updated. The position is open without the stop level the " +
                "entry was sized against.");
    }

    public async Task<long> InsertTradeAsync(BotTrade t, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO bot_trades
              (account_id, symbol, side, strategy, entry_price, quantity, notional_usd, status, opened_at,
               mode, exchange, entry_order_id, fee_usd, exit_algo_id, leverage, margin_mode,
               entry_path)
            VALUES
              (@accountId, @symbol, @side, @strategy, @entryPrice, @qty, @notional, @status, @openedAt,
               @mode, @exchange, @entryOrderId, @feeUsd, @exitAlgoId, @leverage, @marginMode,
               @entryPath)
            RETURNING id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId",  account.Id);
        cmd.Parameters.AddWithValue("symbol",     t.Symbol);
        cmd.Parameters.AddWithValue("side",       t.Side);
        cmd.Parameters.AddWithValue("strategy",   t.Strategy);
        cmd.Parameters.AddWithValue("entryPrice", NpgsqlDbType.Numeric, t.EntryPrice);
        cmd.Parameters.AddWithValue("qty",        NpgsqlDbType.Numeric, t.Quantity);
        cmd.Parameters.AddWithValue("notional",   NpgsqlDbType.Numeric, t.NotionalUsd);
        cmd.Parameters.AddWithValue("status",     t.Status);
        cmd.Parameters.AddWithValue("openedAt",   NpgsqlDbType.TimestampTz, t.OpenedAt);
        cmd.Parameters.AddWithValue("mode",       t.Mode);
        cmd.Parameters.AddWithValue("exchange",   t.Exchange);
        cmd.Parameters.AddWithValue("entryOrderId", t.EntryOrderId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("feeUsd",     NpgsqlDbType.Numeric,
            t.FeeUsd.HasValue ? t.FeeUsd.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("exitAlgoId", t.ExitAlgoId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("leverage",   NpgsqlDbType.Numeric,
            t.Leverage.HasValue ? t.Leverage.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("marginMode", t.MarginMode ?? (object)DBNull.Value);

        // On the INSERT, not a follow-up UPDATE: a row briefly carrying a NULL entry_path
        // would not count toward the path-limited slot.
        cmd.Parameters.AddWithValue("entryPath", t.EntryPath ?? (object)DBNull.Value);

        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task CloseTradeAsync(BotTrade t, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_trades
            SET exit_price   = @exitPrice,
                pnl_usd      = @pnlUsd,
                pnl_pct      = @pnlPct,
                status       = @status,
                closed_at    = @closedAt,
                close_reason = @reason,
                exit_order_id= @exitOrderId,
                fee_usd      = @feeUsd,
                -- Cleared on close: the protective order has either fired or been
                -- cancelled, and a stale algoId on a closed row would make the next
                -- reconciliation pass think there is still something to check.
                exit_algo_id = NULL
            WHERE id = @id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("exitPrice", NpgsqlDbType.Numeric, t.ExitPrice!.Value);
        cmd.Parameters.AddWithValue("pnlUsd",    NpgsqlDbType.Numeric, t.PnlUsd!.Value);
        cmd.Parameters.AddWithValue("pnlPct",    NpgsqlDbType.Numeric, t.PnlPct!.Value);
        cmd.Parameters.AddWithValue("status",    t.Status);
        cmd.Parameters.AddWithValue("closedAt",  NpgsqlDbType.TimestampTz, t.ClosedAt!.Value);
        cmd.Parameters.AddWithValue("reason",    t.CloseReason ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("exitOrderId", t.ExitOrderId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("feeUsd",    NpgsqlDbType.Numeric,
            t.FeeUsd.HasValue ? t.FeeUsd.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("id",        t.Id);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Records the exchange-side OCO guarding an open position. Can only happen after the
    /// entry fills, so the caller logs loudly if this fails.
    /// </summary>
    public async Task UpdateExitAlgoIdAsync(long tradeId, string? algoId, CancellationToken ct = default)
    {
        const string sql = "UPDATE bot_trades SET exit_algo_id = @algoId WHERE id = @id";
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("algoId", algoId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("id",     tradeId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Shrinks a still-open trade to what it holds after a partial exit, carrying the fee
    /// paid. The row stays OPEN so the remainder keeps being managed.
    /// </summary>
    public async Task UpdateOpenQuantityAsync(
        long tradeId, decimal quantity, decimal feeUsd, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_trades
            SET quantity = @qty, fee_usd = @feeUsd
            WHERE id = @id AND status = 'OPEN'
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("qty",    NpgsqlDbType.Numeric, quantity);
        cmd.Parameters.AddWithValue("feeUsd", NpgsqlDbType.Numeric, feeUsd);
        cmd.Parameters.AddWithValue("id",     tradeId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The one column list every <see cref="BotTrade"/> query selects.</summary>
    private const string TradeColumns = """
        id, symbol, side, strategy, entry_price, exit_price, quantity, notional_usd,
        pnl_usd, pnl_pct, status, opened_at, closed_at, close_reason, peak_price,
        mode, exchange, entry_order_id, exit_order_id, fee_usd, exit_algo_id,
        leverage, margin_mode, stop_price, target_price, atr_pct_at_entry,
        entry_path
        """;

    /// <summary>
    /// Every position still OPEN, oldest first, with no row limit: an open position can be
    /// older than any recent-N window, and a missed one would have nothing managing it.
    /// </summary>
    public async Task<IReadOnlyList<BotTrade>> GetOpenTradesAsync(CancellationToken ct = default)
    {
        const string sql = $"""
            SELECT {TradeColumns}
            FROM bot_trades
            WHERE status = 'OPEN'
              AND account_id = @accountId
            ORDER BY opened_at ASC
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<BotTrade>();
        while (await reader.ReadAsync(ct))
            result.Add(MapRow(reader));
        return result;
    }

    /// <summary>Stores the trade's best price since entry (read by the widening and the ratchet).</summary>
    public async Task UpdatePeakPriceAsync(long tradeId, decimal peakPrice, CancellationToken ct = default)
    {
        const string sql = "UPDATE bot_trades SET peak_price = @peak WHERE id = @id";
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("peak", NpgsqlDbType.Numeric, peakPrice);
        cmd.Parameters.AddWithValue("id",   tradeId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Records where the dynamic widening currently has the barriers. Write-only: feeding
    /// these back into the widening would compound it every cycle. Null means not applicable.
    /// </summary>
    public async Task UpdateDynamicLevelsAsync(
        long tradeId, decimal? stopPrice, decimal? targetPrice, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_trades
               SET dynamic_stop_price = @stop, dynamic_target_price = @target
             WHERE id = @id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("stop",   NpgsqlDbType.Numeric, (object?)stopPrice   ?? DBNull.Value);
        cmd.Parameters.AddWithValue("target", NpgsqlDbType.Numeric, (object?)targetPrice ?? DBNull.Value);
        cmd.Parameters.AddWithValue("id",     tradeId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<BotTrade>> GetRecentTradesAsync(
        int limit = 50, CancellationToken ct = default)
    {
        const string sql = $"""
            SELECT {TradeColumns}
            FROM bot_trades
            WHERE account_id = @accountId
            ORDER BY opened_at DESC
            LIMIT @limit
            """;

        await using var conn   = await dataSource.OpenConnectionAsync(ct);
        await using var cmd    = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);
        cmd.Parameters.AddWithValue("limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<BotTrade>();
        while (await reader.ReadAsync(ct))
            result.Add(MapRow(reader));
        return result;
    }

    /// <summary>
    /// Today's realised P&amp;L for this account, optionally narrowed to one instrument and
    /// mode. The daily-loss breaker passes both, so paper results never offset real losses.
    /// </summary>
    public async Task<decimal> GetTodayPnlAsync(
        string? symbol = null, string? mode = null, CancellationToken ct = default)
    {
        const string sql = """
            SELECT COALESCE(SUM(pnl_usd), 0)
            FROM bot_trades
            WHERE DATE(closed_at AT TIME ZONE 'UTC') = CURRENT_DATE
              AND status IN ('CLOSED','STOPPED')
              AND (@symbol IS NULL OR symbol = @symbol)
              AND (@mode   IS NULL OR mode   = @mode)
              AND account_id = @accountId
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);
        cmd.Parameters.AddWithValue("symbol", symbol ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("mode",   mode   ?? (object)DBNull.Value);
        return (decimal)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>
    /// Reads a row by column name, not position, so adding a column can never silently shift
    /// values into the wrong fields.
    /// </summary>
    private static BotTrade MapRow(NpgsqlDataReader r)
    {
        decimal? Dec(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetDecimal(r.GetOrdinal(c));
        string?  Str(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetString(r.GetOrdinal(c));
        DateTime? Dt(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetDateTime(r.GetOrdinal(c));

        return new BotTrade
        {
            Id          = r.GetInt64(r.GetOrdinal("id")),
            Symbol      = r.GetString(r.GetOrdinal("symbol")),
            Side        = r.GetString(r.GetOrdinal("side")),
            Strategy    = r.GetString(r.GetOrdinal("strategy")),
            EntryPrice  = r.GetDecimal(r.GetOrdinal("entry_price")),
            ExitPrice   = Dec("exit_price"),
            Quantity    = r.GetDecimal(r.GetOrdinal("quantity")),
            NotionalUsd = r.GetDecimal(r.GetOrdinal("notional_usd")),
            PnlUsd      = Dec("pnl_usd"),
            PnlPct      = Dec("pnl_pct"),
            Status      = r.GetString(r.GetOrdinal("status")),
            OpenedAt    = r.GetDateTime(r.GetOrdinal("opened_at")),
            ClosedAt    = Dt("closed_at"),
            CloseReason = Str("close_reason"),
            PeakPrice   = Dec("peak_price"),

            Mode         = r.GetString(r.GetOrdinal("mode")),
            Exchange     = r.GetString(r.GetOrdinal("exchange")),
            EntryOrderId = Str("entry_order_id"),
            ExitOrderId  = Str("exit_order_id"),
            FeeUsd       = Dec("fee_usd"),
            ExitAlgoId   = Str("exit_algo_id"),
            Leverage     = Dec("leverage"),
            MarginMode   = Str("margin_mode"),

            StopPrice        = Dec("stop_price"),
            TargetPrice      = Dec("target_price"),
            AtrPctAtEntry    = Dec("atr_pct_at_entry"),
            EntryPath        = Str("entry_path"),
        };
    }
}
