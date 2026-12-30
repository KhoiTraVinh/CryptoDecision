using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>Where the operator's Polymarket wallet is read from. Section "ClientApi:Polymarket".</summary>
public sealed class PolymarketReadSettings
{
    public const string Section = "ClientApi:Polymarket";

    /// <summary>The Polymarket deposit wallet (the funder), not the signing EOA. Empty hides the tab.</summary>
    public string Wallet { get; set; } = "";

    /// <summary>The only account allowed to see the operator's wallet.</summary>
    public int AccountId { get; set; } = 1;

    public string DataApiUrl { get; set; } = "https://data-api.polymarket.com";

    /// <summary>pUSD collateral token (6 decimals).</summary>
    public string CollateralToken { get; set; } = "0xc011a7e12a19f7b1f670d46f03b03f3342e82dfb";

    public string[] PolygonRpcUrls { get; set; } =
        ["https://polygon-bor-rpc.publicnode.com", "https://polygon.drpc.org"];

    /// <summary>Day boundary for daily figures; matches the bot's LocalUtcOffsetHours.</summary>
    public int UtcOffsetHours { get; set; } = 7;

    /// <summary>First local day counted: when the 1c bot was switched on. Positions opened earlier are left out.</summary>
    public DateOnly StatsSince { get; set; } = new(2026, 10, 13);

    /// <summary>The start of <see cref="StatsSince"/> in UTC.</summary>
    public DateTime StatsSinceUtc => DateTime.SpecifyKind(
        StatsSince.ToDateTime(TimeOnly.MinValue).AddHours(-UtcOffsetHours), DateTimeKind.Utc);

    public bool HasWallet => System.Text.RegularExpressions.Regex.IsMatch(Wallet, "^0x[0-9a-fA-F]{40}$");

    /// <summary>When the favourite ladder went live; esports buys above 1c before it were other tests.</summary>
    public DateTimeOffset FavouritesSince { get; set; } = new(2026, 12, 21, 17, 20, 0, TimeSpan.Zero);
}

public sealed record PolyPosition(
    string Token, DateTime EntryAt, string Title, string Outcome, decimal Size, decimal AvgPrice, decimal CurPrice,
    decimal ValueUsd, decimal PnlUsd);

/// <summary>A closed position: <c>At</c> is its last event (fill, sale or redeem), <c>PnlUsd</c> Polymarket's realised figure.</summary>
public sealed record PolyClosed(
    string Token, DateTime At, DateTime EntryAt, string Title, string Outcome,
    decimal Shares, decimal AvgPrice, decimal PnlUsd)
{
    private static readonly string[] Esports = ["Dota 2", "LoL", "Valorant", "Counter-Strike"];

    /// <summary>The esports game named by the title's prefix, or "Other".</summary>
    public string Game => Esports.FirstOrDefault(g => Title.StartsWith(g, StringComparison.OrdinalIgnoreCase)) ?? "Other";

    /// <summary>
    /// "1c", "bothsides", "favourites" or "other", from the average price: the favourite ladder fills
    /// from 30c down, so it never averages 5c. A token bought two ways counts once, under the
    /// dearer one, because Polymarket keeps one position per token.
    /// </summary>
    public string Strategy(DateTimeOffset favouritesSince) =>
        AvgPrice <= 0.02m ? "1c"
        : Game == "Other" || EntryAt < favouritesSince.UtcDateTime ? "other"
        : AvgPrice <= 0.055m ? "bothsides"
        : "favourites";

    /// <summary>Esports count on the day they were bought (the match day), not the day the ticket was redeemed.</summary>
    public DateTime CountedAt => Game == "Other" ? At : EntryAt;
}

/// <summary>
/// Read-only view of the operator's Polymarket wallet from public sources. Data API v2 only
/// (v1 answers 410); some endpoints answer 406 unless gzip is accepted.
/// </summary>
public sealed class PolymarketReadClient(
    IHttpClientFactory factory,
    PolymarketReadSettings settings,
    ILogger<PolymarketReadClient> log)
{
    public const string HttpClientName = "polymarket-read";

    /// <summary>pUSD held in the wallet, or null when no RPC answered.</summary>
    public async Task<decimal?> GetCashAsync(CancellationToken ct)
    {
        var data = "0x70a08231" + settings.Wallet[2..].ToLowerInvariant().PadLeft(64, '0');
        var body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "eth_call",
            @params = new object[] { new { to = settings.CollateralToken, data }, "latest" },
        });

        var http = factory.CreateClient(HttpClientName);
        foreach (var rpc in settings.PolygonRpcUrls)
        {
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = await http.PostAsync(rpc, content, ct);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("result", out var r)
                    && r.GetString() is { Length: > 2 } hex)
                {
                    var raw = BigInteger.Parse("0" + hex[2..], NumberStyles.HexNumber);
                    return (decimal)raw / 1_000_000m;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "[ClientApi] Polygon RPC {Rpc} failed reading pUSD balance", rpc);
            }
        }
        return null;
    }

    /// <summary>Open positions, largest value first. Null when the API cannot be read.</summary>
    public async Task<IReadOnlyList<PolyPosition>?> GetPositionsAsync(CancellationToken ct)
    {
        var doc = await GetJsonAsync($"/v2/positions?user={settings.Wallet}&limit=500", ct);
        if (doc is null) return null;
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            return data.EnumerateArray()
                .Where(p => Dec(p, "current_size") > 0m)
                .Select(p => new PolyPosition(
                    Str(p, "token_id"), UnixTime(p, "first_entry_at"), Str(p, "title"), Str(p, "outcome"), Dec(p, "current_size"), Dec(p, "avg_price"),
                    Dec(p, "current_price"), Dec(p, "current_value"), Dec(p, "total_pnl")))
                .OrderByDescending(p => p.ValueUsd)
                .ToList();
        }
    }

    /// <summary>Closed positions already read, by token. Empty until one read reached the start date.</summary>
    private readonly Dictionary<string, PolyClosed> _closed = [];
    private readonly SemaphoreSlim _closedGate = new(1, 1);

    /// <summary>
    /// Closed positions whose last event is on or after <see cref="PolymarketReadSettings.StatsSince"/>, newest first.
    /// <c>sort_by=TIMESTAMP</c> orders by last event, descending, which lets the read stop early:
    /// the first call reads everything, later ones only back to a day before the newest row held.
    /// Rows is null when the first page cannot be read; Complete is false when the read was cut short.
    /// </summary>
    public async Task<(IReadOnlyList<PolyClosed>? Rows, bool Complete)> GetClosedAsync(CancellationToken ct)
    {
        const int maxPages = 60;
        var since = settings.StatsSinceUtc;

        await _closedGate.WaitAsync(ct);
        try
        {
            var stopAt = _closed.Count > 0 ? _closed.Values.Max(c => c.At).AddDays(-1) : since;
            if (stopAt < since) stopAt = since;

            var (fresh, complete) = await ReadClosedAsync(stopAt, maxPages, ct);
            if (fresh is null || !complete) return (fresh, false);

            foreach (var c in fresh) _closed[c.Token] = c;
            return (_closed.Values.OrderByDescending(c => c.At).ToList(), true);
        }
        finally { _closedGate.Release(); }
    }

    private async Task<(List<PolyClosed>? Rows, bool Complete)> ReadClosedAsync(
        DateTime since, int maxPages, CancellationToken ct)
    {
        var rows = new List<PolyClosed>();
        string? cursor = null;

        for (var page = 0; page < maxPages; page++)
        {
            var path = $"/v2/positions?user={settings.Wallet}&status=closed&sort_by=TIMESTAMP&limit=500"
                     + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var doc = await GetJsonAsync(path, ct);
            if (doc is null) return page == 0 ? (null, false) : (rows, false);

            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return page == 0 ? (null, false) : (rows, false);

                foreach (var p in data.EnumerateArray())
                {
                    var at = UnixTime(p, "last_event_at");
                    if (at < since) return (rows, true);
                    rows.Add(new PolyClosed(
                        Str(p, "token_id"), at, UnixTime(p, "first_entry_at"), Str(p, "title"), Str(p, "outcome"),
                        Dec(p, "total_size"), Dec(p, "avg_price"), Dec(p, "realized_pnl")));
                }

                var more = doc.RootElement.TryGetProperty("pagination", out var pg)
                           && pg.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
                cursor = more && pg.TryGetProperty("next_cursor", out var nc) && nc.ValueKind == JsonValueKind.String
                    ? nc.GetString() : null;
                if (cursor is null) return (rows, true);
            }
        }
        return (rows, false);
    }

    /// <summary>When the wallet last bought, from the newest 500 activity rows; null when none or unreadable.</summary>
    public async Task<DateTime?> GetLastBuyAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"/v2/activity?user={settings.Wallet}&limit=500", ct);
        if (doc is null
            || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var a in data.EnumerateArray())   // newest first
            if (Str(a, "type") == "TRADE" && Str(a, "side") == "BUY")
                return UnixTime(a, "timestamp");

        return null;
    }

    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken ct)
    {
        try
        {
            var http = factory.CreateClient(HttpClientName);
            using var resp = await http.GetAsync(settings.DataApiUrl + path, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                log.LogWarning("[ClientApi] Polymarket Data API {Status} for {Path}: {Body}",
                    (int)resp.StatusCode, path.Split('?')[0], text.Length > 200 ? text[..200] : text);
                return null;
            }
            return JsonDocument.Parse(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "[ClientApi] Polymarket Data API unreachable for {Path}", path.Split('?')[0]);
            return null;
        }
    }

    private static DateTime UnixTime(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : default;

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static decimal Dec(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0m;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDecimal(out var d) ? d : 0m,
            JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0m,
            _ => 0m,
        };
    }
}
