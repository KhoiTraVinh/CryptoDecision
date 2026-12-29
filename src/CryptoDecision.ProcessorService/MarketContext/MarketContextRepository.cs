using Npgsql;

namespace CryptoDecision.ProcessorService.MarketContext;

public sealed record PerpContext(
    string Symbol, string Exchange, DateTimeOffset At,
    decimal FundingRate, decimal OpenInterest, decimal? MarkPrice, decimal? IndexPrice);

/// <summary>One forced close; <c>Side</c> is the position closed (LONG or SHORT), <c>Quantity</c> is in coins.</summary>
public sealed record Liquidation(
    string Symbol, string Exchange, DateTimeOffset At, string Side, decimal Price, decimal Quantity);

/// <summary>Writes the research tables of sql/062. Repeats are ignored, so overlapping reads are safe.</summary>
public sealed class MarketContextRepository(NpgsqlDataSource dataSource)
{
    public async Task<int> InsertAsync(PerpContext c, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO perp_context (symbol, exchange, taken_at, funding_rate, open_interest, mark_price, index_price)
            VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT DO NOTHING
            """);
        Add(cmd, c.Symbol, c.Exchange, c.At, c.FundingRate, c.OpenInterest, c.MarkPrice, c.IndexPrice);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> InsertAsync(string symbol, string exchange, DateTimeOffset at, BookDepth d, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO order_book_depth (symbol, exchange, taken_at, mid_price, spread_bps,
                bid_usd_10, ask_usd_10, bid_usd_50, ask_usd_50, bid_usd_100, ask_usd_100)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11) ON CONFLICT DO NOTHING
            """);
        Add(cmd, symbol, exchange, at, d.Mid, d.SpreadBps, d.Bid10, d.Ask10, d.Bid50, d.Ask50, d.Bid100, d.Ask100);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> InsertAsync(IReadOnlyCollection<Liquidation> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;

        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO liquidations (symbol, exchange, liq_time, side, price, quantity, usd)
            SELECT s, e, t, d, p, q, p * q
            FROM unnest($1::text[], $2::text[], $3::timestamptz[], $4::text[], $5::numeric[], $6::numeric[]) AS r(s, e, t, d, p, q)
            ON CONFLICT DO NOTHING
            """);
        Add(cmd,
            rows.Select(r => r.Symbol).ToArray(), rows.Select(r => r.Exchange).ToArray(),
            rows.Select(r => r.At).ToArray(), rows.Select(r => r.Side).ToArray(),
            rows.Select(r => r.Price).ToArray(), rows.Select(r => r.Quantity).ToArray());
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<DateTimeOffset?> LastLiquidationAsync(string symbol, string exchange, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "SELECT max(liq_time) FROM liquidations WHERE symbol = $1 AND exchange = $2");
        Add(cmd, symbol, exchange);
        return await cmd.ExecuteScalarAsync(ct) is DateTime t ? new DateTimeOffset(t, TimeSpan.Zero) : null;
    }

    private static void Add(NpgsqlCommand cmd, params object?[] values)
    {
        foreach (var v in values) cmd.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
    }
}
