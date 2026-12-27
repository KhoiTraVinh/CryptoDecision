using Npgsql;

namespace CryptoDecision.ProcessorService.Persistence;

/// <summary>
/// Owns the base schema (trades partitioned daily, klines_1m) plus the bot_config and
/// bot_trades columns the bot reads by name. Idempotent.
/// </summary>
public sealed class DatabaseInitializer(
    NpgsqlDataSource dataSource,
    ILogger<DatabaseInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        logger.LogInformation("Initializing ProcessorService schema...");
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx   = await conn.BeginTransactionAsync(ct);
        try
        {
            await CreateExtensionsAsync(conn, ct);
            await CreateTradesTableAsync(conn, ct);
            await CreateKlinesTableAsync(conn, ct);
            await EnsureBotConfigColumnsAsync(conn, ct);
            await EnsureBotTradesAsync(conn, ct);
            await EnsureDailyPartitionsAsync(conn, ct);
            await EnsureDedupIndexAsync(conn, ct);
            await tx.CommitAsync(ct);
            logger.LogInformation("Schema initialization complete");
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static async Task CreateExtensionsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await Exec(conn, "CREATE EXTENSION IF NOT EXISTS pgcrypto;", ct);
        await Exec(conn, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements;", ct);
    }

    private static async Task CreateTradesTableAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await Exec(conn, """
            CREATE TABLE IF NOT EXISTS trades (
                id              BIGSERIAL,
                symbol          VARCHAR(20)      NOT NULL,
                trade_id        BIGINT           NOT NULL,
                price           NUMERIC(20, 8)   NOT NULL,
                quantity        NUMERIC(20, 8)   NOT NULL,
                quote_qty       NUMERIC(20, 8)   NOT NULL,
                is_buyer_maker  BOOLEAN          NOT NULL,
                -- Declared here too (not only sql/004) because the dedup index needs it.
                exchange        VARCHAR(16)      NOT NULL DEFAULT 'BINANCE',
                is_whale        BOOLEAN          NOT NULL GENERATED ALWAYS AS (quote_qty > 100000) STORED,
                trade_time      TIMESTAMPTZ      NOT NULL,
                ingested_at     TIMESTAMPTZ      NOT NULL DEFAULT now(),
                PRIMARY KEY (id, trade_time)     -- partition key must be in PK
            ) PARTITION BY RANGE (trade_time);

            -- Global indexes propagate to future partitions
            CREATE INDEX IF NOT EXISTS ix_trades_symbol
                ON trades (symbol, trade_time DESC);
            CREATE INDEX IF NOT EXISTS ix_trades_whale
                ON trades (is_whale, trade_time DESC)
                WHERE is_whale = true;
            """, ct);
    }

    private static async Task CreateKlinesTableAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await Exec(conn, """
            CREATE TABLE IF NOT EXISTS klines_1m (
                id              BIGSERIAL PRIMARY KEY,
                symbol          VARCHAR(20)    NOT NULL,
                open_time       TIMESTAMPTZ    NOT NULL,
                close_time      TIMESTAMPTZ    NOT NULL,
                open_price      NUMERIC(20, 8) NOT NULL,
                high_price      NUMERIC(20, 8) NOT NULL,
                low_price       NUMERIC(20, 8) NOT NULL,
                close_price     NUMERIC(20, 8) NOT NULL,
                volume          NUMERIC(30, 8) NOT NULL,
                quote_volume    NUMERIC(30, 8) NOT NULL,
                num_trades      INT            NOT NULL,
                ingested_at     TIMESTAMPTZ    NOT NULL DEFAULT now(),
                UNIQUE (symbol, open_time)
            );
            CREATE INDEX IF NOT EXISTS ix_klines_symbol_time
                ON klines_1m (symbol, open_time DESC);
            """, ct);
    }

    /// <summary>
    /// Adds the bot_config columns BotConfigRepository selects by name; a missing one would
    /// fail the config read. Skipped while the table does not exist yet.
    /// </summary>
    private static async Task EnsureBotConfigColumnsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await Exec(conn, """
            DO $$
            BEGIN
                IF to_regclass('public.bot_config') IS NOT NULL THEN
                    ALTER TABLE bot_config
                        -- Why the last entry was refused, and how many today.
                        ADD COLUMN IF NOT EXISTS last_refusal_reason TEXT,
                        ADD COLUMN IF NOT EXISTS last_refusal_at     TIMESTAMPTZ,
                        ADD COLUMN IF NOT EXISTS refusal_count       INTEGER NOT NULL DEFAULT 0,
                        ADD COLUMN IF NOT EXISTS refusal_count_date  DATE,
                        -- What the last sizing produced after the exchange's lot grid.
                        ADD COLUMN IF NOT EXISTS last_sizing_note    TEXT,
                        -- Concurrent positions per side; 0 disables.
                        ADD COLUMN IF NOT EXISTS max_open_per_side   INTEGER NOT NULL DEFAULT 0,
                        ADD COLUMN IF NOT EXISTS max_consecutive_losses INTEGER NOT NULL DEFAULT 5,
                        -- Concurrent HV-path positions.
                        ADD COLUMN IF NOT EXISTS max_open_high_volume INTEGER NOT NULL DEFAULT 1,
                        ADD COLUMN IF NOT EXISTS high_volume_reversal_max_hold_minutes INTEGER NOT NULL DEFAULT 180,
                        -- The app's "amount per trade".
                        ADD COLUMN IF NOT EXISTS fixed_notional_usd NUMERIC(12, 2) NOT NULL DEFAULT 0;
                END IF;
            END
            $$;
            """, ct);
    }

    /// <summary>Creates bot_trades and every column the bot reads; the bot's startup read of it is fatal.</summary>
    private static async Task EnsureBotTradesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await Exec(conn, """
            CREATE TABLE IF NOT EXISTS bot_trades (
                id           BIGSERIAL      PRIMARY KEY,
                symbol       TEXT           NOT NULL,
                side         TEXT           NOT NULL DEFAULT 'BUY',
                entry_price  NUMERIC(18, 8) NOT NULL,
                exit_price   NUMERIC(18, 8),
                quantity     NUMERIC(18, 8) NOT NULL,
                notional_usd NUMERIC(10, 4) NOT NULL,
                pnl_usd      NUMERIC(10, 4),
                pnl_pct      NUMERIC(8,  6),
                status       TEXT           NOT NULL DEFAULT 'OPEN',
                opened_at    TIMESTAMPTZ    NOT NULL DEFAULT NOW(),
                closed_at    TIMESTAMPTZ,
                close_reason TEXT,
                strategy     TEXT           NOT NULL DEFAULT 'UNKNOWN'
            );
            """, ct);

        await Exec(conn, """
            ALTER TABLE bot_trades
                ADD COLUMN IF NOT EXISTS mode           TEXT NOT NULL DEFAULT 'PAPER',
                ADD COLUMN IF NOT EXISTS exchange       TEXT NOT NULL DEFAULT 'BINANCE',
                ADD COLUMN IF NOT EXISTS entry_order_id TEXT,
                ADD COLUMN IF NOT EXISTS exit_order_id  TEXT,
                ADD COLUMN IF NOT EXISTS fee_usd        NUMERIC(18, 8),
                ADD COLUMN IF NOT EXISTS exit_algo_id   TEXT,
                ADD COLUMN IF NOT EXISTS leverage       NUMERIC(6, 2),
                ADD COLUMN IF NOT EXISTS margin_mode    TEXT,
                -- Every bot read filters on it (mirrors sql/057).
                ADD COLUMN IF NOT EXISTS account_id     INT NOT NULL DEFAULT 1,
                ADD COLUMN IF NOT EXISTS entry_rationale  TEXT,
                ADD COLUMN IF NOT EXISTS entry_path       TEXT;
            """, ct);

        // Verdict writes swallow errors, so a missing table would fail silently (mirrors sql/034).
        await Exec(conn, """
            CREATE TABLE IF NOT EXISTS strategy_verdicts (
                strategy     TEXT         PRIMARY KEY,
                symbol       TEXT         NOT NULL,
                code         VARCHAR(48)  NOT NULL,
                detail       TEXT,
                venues       SMALLINT,
                updated_at   TIMESTAMPTZ  NOT NULL DEFAULT now()
            );
            """, ct);

        await Exec(conn, """
            CREATE INDEX IF NOT EXISTS idx_bot_trades_symbol ON bot_trades(symbol);
            CREATE INDEX IF NOT EXISTS bot_trades_account_opened_idx
                ON bot_trades(account_id, opened_at DESC);
            """, ct);
        await Exec(conn, """
            CREATE INDEX IF NOT EXISTS idx_bot_trades_status ON bot_trades(status);
            """, ct);
        await Exec(conn, """
            CREATE INDEX IF NOT EXISTS idx_bot_trades_open ON bot_trades(opened_at) WHERE status = 'OPEN';
            """, ct);
        await Exec(conn, """
            CREATE INDEX IF NOT EXISTS idx_bot_trades_exit_algo_id
                ON bot_trades(exit_algo_id) WHERE exit_algo_id IS NOT NULL;
            """, ct);
    }

    private static async Task EnsureDedupIndexAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        // Idempotency across Kafka redeliveries; trade_time is required by the partitioning.
        await Exec(conn, """
            CREATE UNIQUE INDEX IF NOT EXISTS uq_trades_exchange_trade_id
                ON trades (exchange, trade_id, trade_time);
            """, ct);
    }

    private async Task EnsureDailyPartitionsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        // Yesterday through the day after tomorrow.
        var days = new[] { -1, 0, 1, 2 };
        foreach (var offset in days)
            await EnsureDailyPartitionAsync(conn, DateTime.UtcNow.Date.AddDays(offset), ct);
    }

    public async Task EnsureDailyPartitionAsync(
        NpgsqlConnection conn, DateTime day, CancellationToken ct)
    {
        var from = day.Date;
        var to   = from.AddDays(1);
        var name = $"trades_{from:yyyy_MM_dd}";

        var sql = $"""
            CREATE TABLE IF NOT EXISTS {name}
                PARTITION OF trades
                FOR VALUES FROM ('{from:O}') TO ('{to:O}');

            CREATE INDEX IF NOT EXISTS ix_{name}_symbol_time
                ON {name} (symbol, trade_time DESC);
            """;

        await Exec(conn, sql, ct);
        logger.LogDebug("Ensured partition {Name}", name);
    }

    private static async Task Exec(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
