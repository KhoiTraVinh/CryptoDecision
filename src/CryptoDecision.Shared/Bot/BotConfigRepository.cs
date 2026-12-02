using Npgsql;
using NpgsqlTypes;

namespace CryptoDecision.Shared.Bot;

/// <summary>
/// Reads and writes one account's bot_config row. The row is edited by hand to start and
/// stop the bot (<c>UPDATE bot_config SET enabled = true WHERE id = &lt;account&gt;;</c>);
/// the worker writes its heartbeat, refusals and sizing notes back so they survive a restart.
///
/// The row is chosen by <see cref="BotAccount"/>, fixed for the process. Only the two methods
/// the client API calls take an explicit account id, because that API serves every account.
/// </summary>
public sealed class BotConfigRepository(NpgsqlDataSource dataSource, BotAccount account)
{
    /// <summary>This process's own account's configuration.</summary>
    public Task<BotOptions?> GetConfigAsync(CancellationToken ct = default) =>
        GetConfigAsync(account.Id, ct);

    /// <summary>A named account's configuration (used by the client API).</summary>
    public async Task<BotOptions?> GetConfigAsync(int accountId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT enabled, paper_mode, symbol, exchange, active_strategies,
                   capital_usd, max_open_trades_per_strategy, position_pct,
                   take_profit_pct, stop_loss_pct, cooldown_seconds, max_hold_minutes,
                   COALESCE(high_volume_max_hold_minutes, 60) AS high_volume_max_hold_minutes,
                   COALESCE(high_volume_reversal_max_hold_minutes, 180) AS high_volume_reversal_max_hold_minutes,
                   daily_loss_limit_pct, eval_interval_seconds,
                   COALESCE(use_dynamic_tp_sl, FALSE) AS use_dynamic_tp_sl,
                   COALESCE(max_entries_per_day, 6) AS max_entries_per_day,
                   COALESCE(risk_pct_per_trade, 0.01) AS risk_pct_per_trade,
                   COALESCE(max_open_per_side, 0) AS max_open_per_side,
                   COALESCE(max_open_high_volume, 1) AS max_open_high_volume,
                   COALESCE(suspend_on_high_volume, TRUE) AS suspend_on_high_volume,
                   COALESCE(max_open_total, 5) AS max_open_total,
                   COALESCE(max_consecutive_losses, 5) AS max_consecutive_losses,
                   COALESCE(fixed_notional_usd, 0) AS fixed_notional_usd
            FROM bot_config WHERE id = @accountId
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", accountId);
        await using var r    = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;

        // By column name, so reordering the SELECT can never feed one setting into another.
        return new BotOptions
        {
            Enabled                  = r.GetBoolean(r.GetOrdinal("enabled")),
            PaperMode                = r.GetBoolean(r.GetOrdinal("paper_mode")),
            Symbol                   = r.GetString(r.GetOrdinal("symbol")),
            Exchange                 = r.GetString(r.GetOrdinal("exchange")),
            ActiveStrategies         = ((string[])r.GetValue(r.GetOrdinal("active_strategies"))).ToList(),
            CapitalUsd               = r.GetDecimal(r.GetOrdinal("capital_usd")),
            MaxOpenTradesPerStrategy = r.GetInt32(r.GetOrdinal("max_open_trades_per_strategy")),
            PositionPctOfCapital     = r.GetDecimal(r.GetOrdinal("position_pct")),
            TakeProfitPct            = r.GetDecimal(r.GetOrdinal("take_profit_pct")),
            StopLossPct              = r.GetDecimal(r.GetOrdinal("stop_loss_pct")),
            CooldownSeconds          = r.GetInt32(r.GetOrdinal("cooldown_seconds")),
            MaxHoldMinutes           = r.GetInt32(r.GetOrdinal("max_hold_minutes")),
            HighVolumeMaxHoldMinutes = r.GetInt32(r.GetOrdinal("high_volume_max_hold_minutes")),
            HighVolumeReversalMaxHoldMinutes = r.GetInt32(r.GetOrdinal("high_volume_reversal_max_hold_minutes")),
            DailyLossLimitPct        = r.GetDecimal(r.GetOrdinal("daily_loss_limit_pct")),
            EvalIntervalSeconds      = r.GetInt32(r.GetOrdinal("eval_interval_seconds")),
            UseDynamicTpSl           = r.GetBoolean(r.GetOrdinal("use_dynamic_tp_sl")),
            MaxEntriesPerDay         = r.GetInt32(r.GetOrdinal("max_entries_per_day")),
            RiskPctPerTrade          = r.GetDecimal(r.GetOrdinal("risk_pct_per_trade")),
            MaxOpenPerSide           = r.GetInt32(r.GetOrdinal("max_open_per_side")),
            MaxOpenHighVolume        = r.GetInt32(r.GetOrdinal("max_open_high_volume")),
            SuspendOnHighVolume      = r.GetBoolean(r.GetOrdinal("suspend_on_high_volume")),
            MaxOpenTotal             = r.GetInt32(r.GetOrdinal("max_open_total")),
            MaxConsecutiveLosses     = r.GetInt32(r.GetOrdinal("max_consecutive_losses")),
            FixedNotionalUsd         = r.GetDecimal(r.GetOrdinal("fixed_notional_usd")),
        };
    }

    /// <summary>Writes the heartbeat and runtime stats.</summary>
    public async Task UpdateHeartbeatAsync(
        DateTime lastEvalAt, int openTradeCount, int totalTrades,
        decimal totalPnlUsd, int winCount, int lossCount,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_config
            SET last_heartbeat   = NOW(),
                last_eval_at     = @lastEval,
                open_trade_count = @openCount,
                total_trades     = @totalTrades,
                total_pnl_usd   = @pnl,
                win_count        = @wins,
                loss_count       = @losses,
                updated_at       = NOW()
            WHERE id = @accountId
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);
        cmd.Parameters.AddWithValue("lastEval",    NpgsqlDbType.TimestampTz, lastEvalAt);
        cmd.Parameters.AddWithValue("openCount",   openTradeCount);
        cmd.Parameters.AddWithValue("totalTrades", totalTrades);
        cmd.Parameters.AddWithValue("pnl",         NpgsqlDbType.Numeric, totalPnlUsd);
        cmd.Parameters.AddWithValue("wins",        winCount);
        cmd.Parameters.AddWithValue("losses",      lossCount);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Records that an entry was refused and why, so a bot refusing every entry is visible
    /// with one query. The counter resets on date change.
    /// </summary>
    public async Task RecordEntryRefusalAsync(
        string reason, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_config
            SET last_refusal_reason = @reason,
                last_refusal_at     = NOW(),
                refusal_count       = CASE
                                          WHEN refusal_count_date = CURRENT_DATE
                                          THEN refusal_count + 1
                                          ELSE 1
                                      END,
                refusal_count_date  = CURRENT_DATE,
                updated_at          = NOW()
            WHERE id = @accountId
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);
        // Truncated so it stays readable at a glance.
        cmd.Parameters.AddWithValue("reason",
            reason.Length > 300 ? reason[..300] : reason);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Upserts one strategy's current verdict into strategy_verdicts, overwritten every
    /// cycle. Kept apart from the refusal counter, which would otherwise count nearly every
    /// cycle's abstention.
    /// </summary>
    public async Task RecordVerdictAsync(
        string strategy, string symbol,
        string code, string detail, double aggregateZ,
        int agreeingVenues, int participatingVenues, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO strategy_verdicts
                (strategy, symbol, code, detail, aggregate_z, agree, venues, updated_at)
            VALUES (@strategy, @symbol, @code, @detail, @z, @agree, @venues, NOW())
            ON CONFLICT (strategy) DO UPDATE SET
                symbol      = EXCLUDED.symbol,
                code        = EXCLUDED.code,
                detail      = EXCLUDED.detail,
                aggregate_z = EXCLUDED.aggregate_z,
                agree       = EXCLUDED.agree,
                venues      = EXCLUDED.venues,
                updated_at  = NOW()
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);

        cmd.Parameters.AddWithValue("strategy", strategy);
        cmd.Parameters.AddWithValue("symbol",   symbol);
        cmd.Parameters.AddWithValue("code",
            code.Length > 48 ? code[..48] : code);
        cmd.Parameters.AddWithValue("detail",
            detail.Length > 400 ? detail[..400] : detail);
        cmd.Parameters.AddWithValue("z",      (decimal)Math.Round(aggregateZ, 4));
        cmd.Parameters.AddWithValue("agree",  (short)agreeingVenues);
        cmd.Parameters.AddWithValue("venues", (short)participatingVenues);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Records what the last sizing actually produced after the venue's lot grid, which only
    /// the process that sent the order knows.
    /// </summary>
    public async Task RecordSizingNoteAsync(string note, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE bot_config
            SET last_sizing_note = @note, updated_at = NOW()
            WHERE id = @accountId
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);
        cmd.Parameters.AddWithValue("note", note.Length > 300 ? note[..300] : note);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Sets the order notional chosen in the app; 0 restores risk-based sizing. Bounds are
    /// the caller's job.
    /// </summary>
    public Task SetFixedNotionalAsync(decimal notionalUsd, CancellationToken ct = default) =>
        SetFixedNotionalAsync(account.Id, notionalUsd, ct);

    /// <summary>As above, for a named account (used by the client API).</summary>
    public async Task SetFixedNotionalAsync(
        int accountId, decimal notionalUsd, CancellationToken ct = default)
    {
        const string sql =
            "UPDATE bot_config SET fixed_notional_usd = @n, updated_at = NOW() WHERE id = @accountId";

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("n", notionalUsd);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Disables this account's bot in the database (used by the circuit breakers).</summary>
    public async Task StopBotAsync(CancellationToken ct = default)
    {
        const string sql = "UPDATE bot_config SET enabled = FALSE, updated_at = NOW() WHERE id = @accountId";
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd  = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", account.Id);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
