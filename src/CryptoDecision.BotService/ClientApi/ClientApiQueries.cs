using Npgsql;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>Today's trading, as the bot's own book records it.</summary>
public sealed record TodayTally(int OpenPositions, decimal PnlTodayUsd, int TradesToday);

/// <summary>Whether the loop is running, and when it last looked.</summary>
public sealed record BotState(bool Enabled, bool PaperMode, DateTime? LastEvalAt);

/// <summary>Why the account is idle, and the earliest time the cooldown allows an entry.</summary>
public sealed record WaitingNote(string? Note, DateTime? NextEntryAt);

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
    /// Why nothing is happening for one account, and when it may next enter. Only the
    /// account's active strategies are read: strategy_verdicts keeps a row per strategy that
    /// ever ran, including removed ones.
    ///
    /// The bot skips evaluation while a position is open or the cooldown runs, so the verdict
    /// row is not refreshed then and still reads like the moment of the last entry. Those
    /// states, and the block after a stop-out, are therefore reported from bot_trades, and a
    /// verdict older than <see cref="StaleVerdict"/> is dropped rather than shown as current.
    /// </summary>
    public async Task<WaitingNote> GetWaitingNoteAsync(
        int accountId, IReadOnlyList<string> strategies, int cooldownSeconds,
        int stopBlockMinutes, CancellationToken ct)
    {
        // close_reason values match TradingBotService.IsStopExit.
        const string sql = """
            SELECT s.strategy,
                   v.detail,
                   v.updated_at,
                   (SELECT max(opened_at) FROM bot_trades t
                     WHERE t.account_id = @accountId AND t.strategy = s.strategy),
                   (SELECT count(*) FROM bot_trades t
                     WHERE t.account_id = @accountId AND t.strategy = s.strategy
                       AND t.status = 'OPEN'),
                   (SELECT max(coalesce(closed_at, opened_at)) FROM bot_trades t
                     WHERE t.account_id = @accountId AND t.strategy = s.strategy
                       AND t.close_reason IN ('SL', 'EXCHANGE_SL'))
            FROM unnest(@strategies) AS s(strategy)
            LEFT JOIN strategy_verdicts v ON v.strategy = s.strategy
            """;

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("strategies", strategies.ToArray());
        await using var r = await cmd.ExecuteReaderAsync(ct);

        var now = DateTime.UtcNow;
        var parts = new List<(string Strategy, string Text)>();
        DateTime? nextEntryAt = null;

        while (await r.ReadAsync(ct))
        {
            var strategy  = r.GetString(0);
            var detail    = r.IsDBNull(1) ? null : r.GetString(1);
            var updated   = r.IsDBNull(2) ? (DateTime?)null : r.GetDateTime(2);
            var lastEntry = r.IsDBNull(3) ? (DateTime?)null : r.GetDateTime(3);
            var open      = r.GetInt64(4);
            var lastStop  = r.IsDBNull(5) ? (DateTime?)null : r.GetDateTime(5);

            if (open > 0)
            {
                parts.Add((strategy,
                    "Holding a position. It closes at its stop, its target or the time limit."));
                continue;
            }

            var stopUntil = lastStop is { } s && stopBlockMinutes > 0
                ? s.AddMinutes(stopBlockMinutes) : DateTime.MinValue;
            var coolUntil = lastEntry is { } e && cooldownSeconds > 0
                ? e.AddSeconds(cooldownSeconds) : DateTime.MinValue;
            var until = stopUntil > coolUntil ? stopUntil : coolUntil;

            if (until > now)
            {
                if (nextEntryAt is null || until < nextEntryAt) nextEntryAt = until;
                parts.Add((strategy, stopUntil >= coolUntil
                    ? $"Paused after a stop-loss: no new entry for {Span(stopBlockMinutes * 60)} after a stop."
                    : $"Resting after the last trade: no new entry for {Span(cooldownSeconds)} after each one."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(detail) || updated is null || now - updated > StaleVerdict)
                continue;

            // The phone gets only the first sentence: what is being waited for.
            var stop = detail.IndexOf(". ", StringComparison.Ordinal);
            parts.Add((strategy, (stop > 0 ? detail[..(stop + 1)] : detail).Trim()));
        }

        // The strategy name only tells strategies apart; with one active it is noise.
        var note = parts.Count switch
        {
            0 => null,
            1 => parts[0].Text,
            _ => string.Join("\n", parts.Select(p => $"{p.Strategy}: {p.Text}")),
        };
        return new WaitingNote(note, nextEntryAt);
    }

    /// <summary>
    /// The loop refreshes verdicts every 30 seconds while it evaluates; anything much older
    /// describes a market that has moved on.
    /// </summary>
    private static readonly TimeSpan StaleVerdict = TimeSpan.FromMinutes(5);

    private static string Span(int seconds) =>
        seconds < 3600 ? $"{seconds / 60} min" : $"{seconds / 3600.0:0.#} h";
}
