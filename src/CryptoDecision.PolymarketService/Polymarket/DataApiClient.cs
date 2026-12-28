using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>
/// Polymarket's public Data API: positions and activity, the bot's restart-safe memory.
/// Uses v2 (v1 answers 410 Gone): rows wrapped in `data`, cursor paging only (`offset` is
/// rejected), snake_case fields with `size` renamed `current_size`.
/// </summary>
public sealed class DataApiClient(
    HttpClient http,
    IOptions<PolymarketOptions> options,
    ILogger<DataApiClient> log)
{
    private readonly PolymarketOptions _opt = options.Value;

    /// <summary>Guard against a cursor that never terminates (10 pages = 5,000 positions).</summary>
    private const int MaxPages = 10;

    /// <summary>One fill of ours: maker or taker, buy or sell.</summary>
    private sealed record Trade(string Token, string? Side, decimal Price, decimal Size);

    /// <summary>
    /// Our trades from the latest activity page; null when the reply has no rows array, and throws
    /// on a failed read. Activity, not the trade tape: the tape omits maker fills, and a
    /// take-profit is always the maker.
    /// </summary>
    private async Task<List<Trade>?> ReadTradesAsync(string address, CancellationToken ct)
    {
        var url = $"{_opt.DataApiUrl}/v2/activity?user={Uri.EscapeDataString(address)}&limit=500";
        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;

        var trades = new List<Trade>();
        foreach (var a in data.EnumerateArray())
            if (Str(a, "type") == "TRADE" && Str(a, "token_id") is { Length: > 0 } token)
                trades.Add(new Trade(token, Str(a, "side"), Dec(a, "price"), Dec(a, "size")));

        return trades;
    }

    /// <summary>
    /// Shares SOLD per token, and shares BOUGHT at or above <paramref name="pairFloor"/> (pair
    /// legs), from the latest activity page. Null when unreadable, so the caller never sells twice.
    /// </summary>
    public async Task<(Dictionary<string, decimal> Sold, Dictionary<string, decimal> PairBought)?> GetTradeTotalsAsync(
        string address, decimal pairFloor, CancellationToken ct)
    {
        try
        {
            if (await ReadTradesAsync(address, ct) is not { } trades) return null;

            var sold = new Dictionary<string, decimal>();
            var pairBought = new Dictionary<string, decimal>();
            foreach (var t in trades)
            {
                if (t.Side == "SELL")
                    sold[t.Token] = sold.GetValueOrDefault(t.Token) + t.Size;
                else if (t.Side == "BUY" && t.Price >= pairFloor)
                    pairBought[t.Token] = pairBought.GetValueOrDefault(t.Token) + t.Size;
            }

            return (sold, pairBought);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Activity read failed; no take-profit this sync");
            return null;
        }
    }

    /// <summary>
    /// <paramref name="team"/>'s price in a market just before <paramref name="before"/>: the
    /// size-weighted price of the last 10 trades before it (a trade on the other team at p counts
    /// as 1-p). Null when fewer than 3 trades preceded it or the tape cannot be read.
    /// </summary>
    public async Task<decimal?> GetPriceBeforeAsync(string conditionId, string team, DateTimeOffset before, CancellationToken ct)
    {
        var pre = new List<(long Ts, decimal Price, decimal Size)>();
        string? cursor = null;
        try
        {
            for (var page = 0; page < 6; page++)
            {
                var url = $"{_opt.DataApiUrl}/v2/trades?condition_id={Uri.EscapeDataString(conditionId)}&limit=1000" +
                          (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
                using var response = await http.GetAsync(url, ct);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return null;

                foreach (var t in data.EnumerateArray())
                {
                    if (!t.TryGetProperty("timestamp", out var tsEl) || !tsEl.TryGetInt64(out var ts)) continue;
                    if (ts >= before.ToUnixTimeSeconds()) continue;
                    var price = Dec(t, "price");
                    pre.Add((ts, Str(t, "outcome") == team ? price : 1m - price, Dec(t, "size")));
                }

                cursor = doc.RootElement.TryGetProperty("pagination", out var pg)
                         && pg.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True
                         && pg.TryGetProperty("next_cursor", out var nc) && nc.ValueKind == JsonValueKind.String
                    ? nc.GetString() : null;
                if (cursor is null) break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Trade read for series {Condition} failed", conditionId[..Math.Min(12, conditionId.Length)]);
            return null;
        }

        var last = pre.OrderBy(t => t.Ts).TakeLast(10).ToList();
        var size = last.Sum(t => t.Size);
        return last.Count < 3 || size <= 0m ? null : last.Sum(t => t.Price * t.Size) / size;
    }

    /// <summary>A token's price as of <paramref name="at"/>; null when there is none or it cannot be read.</summary>
    public async Task<decimal?> GetPriceAtAsync(string token, DateTimeOffset at, CancellationToken ct)
    {
        try
        {
            var url = $"{_opt.DataApiUrl}/v2/prices-history?token_id={Uri.EscapeDataString(token)}&as_of={at.ToUnixTimeSeconds()}";
            using var response = await http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                   && data.GetArrayLength() > 0 && data[0].TryGetProperty("price", out _)
                ? Dec(data[0], "price")
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Price read failed");
            return null;
        }
    }

    /// <summary>
    /// Shares BOUGHT per token at prices in [<paramref name="minPrice"/>, <paramref name="maxPrice"/>]
    /// over the latest activity page; null when unreadable, so the caller never buys twice.
    /// </summary>
    public async Task<Dictionary<string, decimal>?> GetBoughtByTokenAsync(
        string address, decimal minPrice, decimal maxPrice, CancellationToken ct)
    {
        try
        {
            if (await ReadTradesAsync(address, ct) is not { } trades) return null;

            var bought = new Dictionary<string, decimal>();
            foreach (var t in trades)
                if (t.Side == "BUY" && t.Price >= minPrice && t.Price <= maxPrice)
                    bought[t.Token] = bought.GetValueOrDefault(t.Token) + t.Size;
            return bought;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Activity read failed; the ladder places nothing this sync");
            return null;
        }
    }

    /// <summary>
    /// Shares SOLD per token and price (rounded to the cent) over the latest activity page; null
    /// when unreadable, so the caller never sells a level twice.
    /// </summary>
    public async Task<Dictionary<string, Dictionary<decimal, decimal>>?> GetSoldByTokenPriceAsync(string address, CancellationToken ct)
    {
        try
        {
            if (await ReadTradesAsync(address, ct) is not { } trades) return null;

            var sold = new Dictionary<string, Dictionary<decimal, decimal>>();
            foreach (var t in trades.Where(t => t.Side == "SELL"))
            {
                var byPrice = sold.TryGetValue(t.Token, out var d) ? d : sold[t.Token] = [];
                var price = Math.Round(t.Price, 2);
                byPrice[price] = byPrice.GetValueOrDefault(price) + t.Size;
            }
            return sold;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Activity read failed; no ladder take-profit this sync");
            return null;
        }
    }

    /// <summary>
    /// What <paramref name="address"/> holds. Throws on failure rather than returning empty:
    /// "API down" must not look like "owns nothing", or a blip causes duplicate entries.
    /// </summary>
    public async Task<IReadOnlyList<ExchangePosition>> GetPositionsAsync(string address, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(address)) return [];

        var positions = new List<ExchangePosition>();
        string? cursor = null;

        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"{_opt.DataApiUrl}/v2/positions?user={Uri.EscapeDataString(address)}&limit=500";
            if (!string.IsNullOrEmpty(cursor)) url += $"&cursor={Uri.EscapeDataString(cursor)}";

            using var response = await http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            // { "data": [...], "pagination": { "next_cursor": ... } }
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                break;

            foreach (var p in data.EnumerateArray())
            {
                var tokenId = Str(p, "token_id");
                var conditionId = Str(p, "condition_id");
                if (string.IsNullOrEmpty(tokenId) || string.IsNullOrEmpty(conditionId)) continue;

                var size = Dec(p, "current_size");
                if (size <= 0) continue;

                positions.Add(new ExchangePosition(
                    tokenId, conditionId, Str(p, "outcome") ?? "", size, Dec(p, "avg_price")));
            }

            cursor = doc.RootElement.TryGetProperty("pagination", out var pg)
                ? Str(pg, "next_cursor")
                : null;

            if (string.IsNullOrEmpty(cursor) || data.GetArrayLength() == 0) break;
        }

        log.LogDebug("Data API reports {Count} open positions for {Address}", positions.Count, address);
        return positions;
    }

    private static string? Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal Dec(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var v)) return 0m;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDecimal(out var d) ? d : 0m,
            JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0m,
            _ => 0m,
        };
    }
}
