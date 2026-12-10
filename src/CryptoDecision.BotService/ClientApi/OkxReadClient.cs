using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>The customer's OKX credentials, decrypted, for one call.</summary>
public sealed record OkxCreds(string ApiKey, string Secret, string Passphrase);

/// <summary>A parsed OKX reply, or the reason there isn't one.</summary>
public sealed record OkxReadResult(bool Ok, JsonElement Data, string? Code, string? Error);

/// <summary>
/// Signed GETs with per-call credentials. Read-only by design, so it is safe to point at a
/// customer's key.
/// </summary>
public sealed class OkxReadClient(
    IHttpClientFactory factory,
    ILogger<OkxReadClient> log)
{
    public const string HttpClientName = "okx-client-api";

    /// <summary>Signed GET. Returns the <c>data</c> element on success.</summary>
    public async Task<OkxReadResult> GetAsync(OkxCreds creds, string path, CancellationToken ct)
    {
        var http = factory.CreateClient(HttpClientName);

        var timestamp = DateTime.UtcNow.ToString(
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        // timestamp + VERB + path-with-query + body.
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(creds.Secret));
        var signature = Convert.ToBase64String(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(timestamp + "GET" + path)));

        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("OK-ACCESS-KEY", creds.ApiKey);
        req.Headers.Add("OK-ACCESS-SIGN", signature);
        req.Headers.Add("OK-ACCESS-TIMESTAMP", timestamp);
        req.Headers.Add("OK-ACCESS-PASSPHRASE", creds.Passphrase);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        string text;
        try
        {
            using var resp = await http.SendAsync(req, ct);
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "[ClientApi] OKX unreachable for {Path}", path);
            return new OkxReadResult(false, default, null, "Could not reach OKX.");
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) ? c.GetString() : null;
            var msg  = root.TryGetProperty("msg",  out var m) ? m.GetString() : null;

            if (code != "0")
                return new OkxReadResult(false, default, code, Friendly(code, msg));

            // Cloned: the document is disposed when this scope ends.
            var data = root.TryGetProperty("data", out var d) ? d.Clone() : default;
            return new OkxReadResult(true, data, code, null);
        }
        catch (JsonException)
        {
            // HTML usually means Cloudflare blocked us, not OKX.
            log.LogWarning("[ClientApi] Non-JSON reply from OKX for {Path}", path);
            return new OkxReadResult(false, default, null, "OKX returned an unexpected reply.");
        }
    }

    /// <summary>Distinct messages for the OKX errors a customer can fix.</summary>
    public static string Friendly(string? code, string? msg) => code switch
    {
        "50110" => $"This server's IP is not on the key's whitelist. Add it on the OKX API "
                 + $"page and try again. (OKX said: {msg})",
        "50111" or "50113" or "50102" =>
            "The key, secret or passphrase does not match. Check all three.",
        "50114" => "That key is not permitted from this server.",
        _ => $"OKX rejected the request: {msg ?? code ?? "unknown error"}",
    };

    /// <summary>Closed positions, or the <see cref="Friendly"/> reason they could not be read.</summary>
    public sealed record ClosedPositionsResult(IReadOnlyList<ClosedPosition>? Positions, string? Error);

    /// <summary>One closed position, as OKX settled it.</summary>
    public sealed record ClosedPosition(
        string Side, string Symbol, DateTime ClosedAt, string CloseReason, decimal PnlUsd);

    /// <summary>
    /// Closed positions from the exchange. Reports OKX's <c>realizedPnl</c> (fees and funding
    /// netted), not the bot's <c>pnl_usd</c>, to match the customer's statement.
    /// </summary>
    public async Task<ClosedPositionsResult> GetClosedPositionsAsync(
        OkxCreds creds, int limit, string? instId, CancellationToken ct)
    {
        // Filtered at OKX so the row limit is spent on the traded pair.
        var query = $"/api/v5/account/positions-history?instType=SWAP&limit={limit}"
                  + (string.IsNullOrWhiteSpace(instId) ? "" : $"&instId={instId}");

        var res = await GetAsync(creds, query, ct);

        if (!res.Ok)
            return new ClosedPositionsResult(null, res.Error ?? "OKX did not answer.");
        if (res.Data.ValueKind != JsonValueKind.Array)
            return new ClosedPositionsResult(null, "OKX returned an unexpected reply.");

        var list = new List<ClosedPosition>();
        foreach (var p in res.Data.EnumerateArray())
        {
            string? Str(string n) => p.TryGetProperty(n, out var v) ? v.GetString() : null;

            decimal Dec(string n) =>
                decimal.TryParse(Str(n), NumberStyles.Any, CultureInfo.InvariantCulture, out var d)
                    ? d : 0m;

            // uTime is when the position closed; cTime is when it opened.
            var closedAt = long.TryParse(Str("uTime"), out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                : default;

            list.Add(new ClosedPosition(
                (Str("direction") ?? Str("posSide") ?? "").ToUpperInvariant(),
                Str("instId") ?? "",
                closedAt,
                CloseReason(Str("type"), Dec("liqPenalty")),
                Dec("realizedPnl")));
        }
        return new ClosedPositionsResult(list, null);
    }

    /// <summary>Only types 1 and 2 are documented, so liquidation is detected from liqPenalty.</summary>
    private string CloseReason(string? type, decimal liqPenalty)
    {
        if (liqPenalty != 0m) return "Liquidated";

        switch (type)
        {
            case "1": return "Closed partially";
            case "2": return "Closed";
            default:
                if (!string.IsNullOrEmpty(type))
                    log.LogInformation(
                        "[ClientApi] positions-history returned close type {Type}, which is not "
                      + "mapped. Reported to the customer as \"Closed\".", type);
                return "Closed";
        }
    }

    /// <summary>Spendable USDT + USDC, so a customer funded in either sees a balance.</summary>
    public async Task<decimal?> GetAvailableUsdAsync(OkxCreds creds, CancellationToken ct)
    {
        var res = await GetAsync(creds, "/api/v5/account/balance", ct);
        if (!res.Ok || res.Data.ValueKind != JsonValueKind.Array || res.Data.GetArrayLength() == 0)
            return null;

        if (!res.Data[0].TryGetProperty("details", out var details)
            || details.ValueKind != JsonValueKind.Array)
            return null;

        decimal total = 0m;
        var found = false;

        foreach (var leg in details.EnumerateArray())
        {
            var ccy = leg.TryGetProperty("ccy", out var c) ? c.GetString() : null;
            if (ccy is not ("USDT" or "USDC")) continue;

            var raw = leg.TryGetProperty("availBal", out var a) ? a.GetString() : null;
            if (decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
            {
                total += v;
                found = true;
            }
        }

        return found ? total : null;
    }
}
