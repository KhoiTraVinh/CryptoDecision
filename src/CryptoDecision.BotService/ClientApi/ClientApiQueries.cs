using Npgsql;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>Today's trading, as the bot's own book records it.</summary>
public sealed record TodayTally(int OpenPositions, decimal PnlTodayUsd, int TradesToday);

/// <summary>Whether the loop is running, and when it last looked.</summary>
public sealed record BotState(bool Enabled, bool PaperMode, DateTime? LastEvalAt);

/// <summary>Read-only queries behind /api/status. Touches no credentials.</summary>
public sealed class ClientApiQueries(NpgsqlDataSource db)
{
    /// <summary>
    /// Read directly because BotConfigRepository does not select <c>last_eval_at</c> — the
    /// only thing that tells a stopped loop from a crashed one (both report enabled).
    /// </summary>
    public async Task<BotState?> GetBotStateAsync(int accountId, CancellationToken ct)
    {
        const string sql =
            "SELECT enabled, paper_mode, last_eval_at FROM bot_config WHERE id = @accountId";

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", accountId);
        await using var r = await cmd.ExecuteReaderAsync(ct);

        if (!await r.ReadAsync(ct)) return null;
        return new BotState(
            r.GetBoolean(0),
            r.GetBoolean(1),
            r.IsDBNull(2) ? null : r.GetDateTime(2));
    }

    /// <summary>Today's counts from bot_trades, scoped to one account.</summary>
    public async Task<TodayTally> GetTodayAsync(int accountId, CancellationToken ct)
    {
        // UTC day boundary, matching every other date bucket in the schema.
        const string sql = """
            SELECT
                (SELECT count(*) FROM bot_trades
                   WHERE status = 'OPEN' AND account_id = @accountId),
                (SELECT coalesce(sum(pnl_usd), 0) FROM bot_trades
                   WHERE closed_at >= date_trunc('day', now() AT TIME ZONE 'UTC')
                     AND account_id = @accountId),
                (SELECT count(*) FROM bot_trades
                   WHERE opened_at >= date_trunc('day', now() AT TIME ZONE 'UTC')
                     AND account_id = @accountId)
            """;

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", accountId);
        await using var r = await cmd.ExecuteReaderAsync(ct);

        if (!await r.ReadAsync(ct)) return new TodayTally(0, 0m, 0);
        return new TodayTally(r.GetInt32(0), r.GetDecimal(1), r.GetInt32(2));
    }

    /// <summary>
    /// Why nothing is happening, in the strategies' own words from strategy_verdicts (market
    /// state, shared by all accounts).
    /// </summary>
    public async Task<string?> GetWaitingNoteAsync(CancellationToken ct)
    {
        const string sql = """
            SELECT strategy, detail
            FROM strategy_verdicts
            ORDER BY updated_at DESC
            """;

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);

        var parts = new List<string>();
        while (await r.ReadAsync(ct))
        {
            var detail = r.IsDBNull(1) ? null : r.GetString(1);
            if (string.IsNullOrWhiteSpace(detail)) continue;

            // The phone gets only the first sentence: what is being waited for.
            var stop = detail.IndexOf(". ", StringComparison.Ordinal);
            var head = stop > 0 ? detail[..(stop + 1)] : detail;
            parts.Add($"{r.GetString(0)}: {head.Trim()}");
        }

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }
}
