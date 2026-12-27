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
}

public sealed record PolyPosition(
    string Title, string Outcome, decimal Size, decimal AvgPrice, decimal CurPrice,
    decimal ValueUsd, decimal PnlUsd);

/// <summary>A closed position: <c>At</c> is its last event (fill, sale or redeem), <c>PnlUsd</c> Polymarket's realised figure.</summary>
public sealed record PolyClosed(DateTime At, decimal PnlUsd);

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
                    Str(p, "title"), Str(p, "outcome"), Dec(p, "current_size"), Dec(p, "avg_price"),
                    Dec(p, "current_price"), Dec(p, "current_value"), Dec(p, "total_pnl")))
                .OrderByDescending(p => p.ValueUsd)
                .ToList();
        }
    }

    /// <summary>
    /// Closed positions whose last event is at or after <paramref name="since"/>, newest first.
    /// <c>sort_by=TIMESTAMP</c> orders by last event, descending, which lets the read stop early.
    /// Rows is null when the first page cannot be read; Complete is false when the page cap cut it short.
    /// </summary>
    public async Task<(IReadOnlyList<PolyClosed>? Rows, bool Complete)> GetClosedSinceAsync(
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
                    rows.Add(new PolyClosed(at, Dec(p, "realized_pnl")));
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
