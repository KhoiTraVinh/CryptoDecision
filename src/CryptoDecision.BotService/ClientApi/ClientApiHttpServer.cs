using System.Net;
using System.Text;
using System.Text.Json;
using CryptoDecision.BotService.Bot;
using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>
/// The API the customer's phone talks to: /api/health, /api/link (POST/GET/DELETE),
/// /api/settings (GET/PUT), /api/status and /api/history. Raw <see cref="HttpListener"/>,
/// since a worker service has no Kestrel.
///
/// Reached publicly through a Cloudflare tunnel that terminates TLS, so every handler
/// assumes hostile input, and this plain-HTTP port must never be exposed directly. One
/// process serves every account; the bearer token identifies which.
/// </summary>
public sealed class ClientApiHttpServer(
    ClientLinkStore store,
    ClientApiQueries queries,
    OkxCredentialVerifier verifier,
    OkxReadClient okx,
    OkxOptions okxOptions,
    IOkxCredentialSource credentials,
    BotConfigRepository configRepo,
    BotAccount self,
    StrategyEvaluator evaluator,
    IConfiguration config,
    ILogger<ClientApiHttpServer> log) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private sealed record LinkRequest(string? ApiKey, string? SecretKey, string? Passphrase);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var port = config.GetValue("ClientApi:Port", 8090);

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:{port}/");
        listener.Start();
        log.LogInformation(
            "[ClientApi] Listening on :{Port}. Public access is expected to arrive through the "
          + "tunnel, which terminates TLS — do not expose this port directly.", port);

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext? http = null;
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                http = await listener.GetContextAsync().WaitAsync(ct);
                started.Restart();
                await RouteAsync(http, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError(ex, "[ClientApi] Unhandled error on {Method} {Path}",
                    http?.Request.HttpMethod, http?.Request.Url?.AbsolutePath);
                // Details go to the log; the client gets a flat message.
                if (http is not null)
                    try { await WriteAsync(http, 500, new { error = "Server error." }); }
                    catch { /* client already gone */ }
            }
            finally
            {
                // One line per request, so a client-side "Failed to fetch" can be matched to
                // what the server did with the request, or to its absence.
                if (http is not null && http.Request.HttpMethod != "OPTIONS")
                    log.LogInformation("[ClientApi] {Method} {Path} -> {Status} in {Ms} ms",
                        http.Request.HttpMethod, http.Request.Url?.AbsolutePath,
                        http.Response.StatusCode, started.ElapsedMilliseconds);

                try { http?.Response.Close(); } catch { }
            }
        }

        listener.Stop();
    }

    private async Task RouteAsync(HttpListenerContext http, CancellationToken ct)
    {
        var path   = http.Request.Url?.AbsolutePath.TrimEnd('/') ?? "";
        var method = http.Request.HttpMethod;

        // The app is a WebView on a capacitor:// or https://localhost origin, so requests
        // are cross-origin and JSON bodies are preflighted.
        http.Response.Headers["Access-Control-Allow-Origin"]  = "*";
        http.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization";
        http.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";

        if (method == "OPTIONS") { http.Response.StatusCode = 204; return; }

        switch (path, method)
        {
            case ("/api/health", "GET"):
                await WriteAsync(http, 200, new { ok = true });
                return;

            case ("/api/link", "POST"):
                await LinkAsync(http, ct);
                return;

            case ("/api/link", "GET"):
                await GetLinkAsync(http, ct);
                return;

            case ("/api/link", "DELETE"):
                await UnlinkAsync(http, ct);
                return;

            case ("/api/settings", "GET"):
                await GetSettingsAsync(http, ct);
                return;

            case ("/api/settings", "PUT"):
                await PutSettingsAsync(http, ct);
                return;

            case ("/api/status", "GET"):
                await GetStatusAsync(http, ct);
                return;

            case ("/api/history", "GET"):
                await GetHistoryAsync(http, ct);
                return;

            default:
                await WriteAsync(http, 404, new { error = "No such endpoint." });
                return;
        }
    }

    /* ── POST /api/link ─────────────────────────────────────────────────── */

    private async Task LinkAsync(HttpListenerContext http, CancellationToken ct)
    {
        LinkRequest? body;
        try
        {
            using var reader = new StreamReader(http.Request.InputStream, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(ct);

            // Bounded: this endpoint is public and unauthenticated.
            if (raw.Length > 4096)
            {
                await WriteAsync(http, 400, new { error = "Request too large." });
                return;
            }
            body = JsonSerializer.Deserialize<LinkRequest>(raw, Json);
        }
        catch (JsonException)
        {
            await WriteAsync(http, 400, new { error = "Malformed request." });
            return;
        }

        var apiKey = body?.ApiKey?.Trim();
        var secret = body?.SecretKey?.Trim();
        var pass   = body?.Passphrase?.Trim();

        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(pass))
        {
            await WriteAsync(http, 400, new { error = "Send apiKey, secretKey and passphrase." });
            return;
        }

        // Verified against OKX before anything is stored, so a bad permission or missing IP
        // whitelist fails while the customer is on the screen that can fix it.
        var check = await verifier.CheckAsync(apiKey, secret, pass, ct);
        if (!check.Ok)
        {
            log.LogInformation("[ClientApi] Link refused: {Error}", check.Error);
            await WriteAsync(http, 400, new { error = check.Error });
            return;
        }

        // Accounts are provisioned by the operator with a container that trades them, so a
        // key arriving when every slot is taken is refused rather than parked unwatched.
        var accountId = await store.AllocateAccountAsync(apiKey, ct);
        if (accountId is null)
        {
            log.LogWarning(
                "[ClientApi] Link refused for {Masked}: every provisioned account already has "
              + "a key. Provision another (a bot_config row plus a container started with a "
              + "matching Bot__AccountId) before linking this one.",
                ClientLinkStore.Mask(apiKey));

            await WriteAsync(http, 409, new
            {
                error = "This server has no free trading account. Contact the operator.",
            });
            return;
        }

        var token = await store.LinkAsync(
            accountId.Value, apiKey, secret, pass, check.Permissions!, check.Uid, ct);

        // Drop this process's cached key so a re-link takes effect now. Other containers
        // pick up the change on their own 15-second TTL.
        if (accountId.Value == self.Id)
            (credentials as LinkedOkxCredentialSource)?.Invalidate();

        log.LogWarning(
            "[ClientApi] OKX key {Masked} LINKED to account {Account} (uid {Uid}, perm {Perm}). "
          + "That account's bot can now place real orders on it.",
            ClientLinkStore.Mask(apiKey), accountId.Value, check.Uid ?? "?", check.Permissions);

        await WriteAsync(http, 200, new
        {
            token,
            apiKeyMasked = ClientLinkStore.Mask(apiKey),
            permissions  = check.Permissions,
        });
    }

    /* ── GET / DELETE /api/link ─────────────────────────────────────────── */

    private async Task GetLinkAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        await WriteAsync(http, 200, new
        {
            apiKeyMasked = link.ApiKeyMasked,
            permissions  = link.Permissions,
            linkedAt     = link.LinkedAt,
        });
    }

    private async Task UnlinkAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        await store.UnlinkAsync(link.AccountId, ct);

        // Unlink is a kill switch: effective now here, within the 15-second TTL elsewhere.
        if (link.AccountId == self.Id)
            (credentials as LinkedOkxCredentialSource)?.Invalidate();

        log.LogWarning(
            "[ClientApi] OKX key {Masked} UNLINKED. No further orders will be placed for it.",
            link.ApiKeyMasked);

        await WriteAsync(http, 200, new { ok = true });
    }

    /* ── /api/settings ──────────────────────────────────────────────────── */

    /// <summary>
    /// The size bounds the app shows and the server enforces. The ceiling is
    /// Okx:MaxOrderNotionalUsd, not the balance: with leverage a position can exceed its
    /// collateral.
    /// </summary>
    private (decimal Min, decimal Max) SizeBounds()
    {
        var min = config.GetValue("ClientApi:MinAmountUsd", 10m);
        var max = okxOptions.MaxOrderNotionalUsd;
        return (min, max);
    }

    /// <summary>
    /// The stop the bot would actually place (largest across active strategies), which the app
    /// multiplies by the size to show the maximum loss. Read from the strategy, not from
    /// bot_config.stop_loss_pct, which is only a fallback.
    /// </summary>
    private async Task<decimal?> LiveStopPctAsync(int accountId, CancellationToken ct)
    {
        var opts = await configRepo.GetConfigAsync(accountId, ct);
        if (opts is null) return null;

        decimal? worst = null;
        foreach (var strat in opts.ActiveStrategies)
        {
            var profile = evaluator.DescribeRisk(strat, opts);
            if (profile is null) continue;
            if (worst is null || profile.StopPct > worst) worst = profile.StopPct;
        }
        return worst;
    }

    private async Task GetSettingsAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        var (min, max) = SizeBounds();

        await WriteAsync(http, 200, new
        {
            amountPerTradeUsd = (await configRepo.GetConfigAsync(link.AccountId, ct))?.FixedNotionalUsd is > 0m and var a ? a : (decimal?)null,
            minAmountUsd      = min,
            maxAmountUsd      = max,
            stopPct           = await LiveStopPctAsync(link.AccountId, ct),
        });
    }

    private sealed record SettingsRequest(decimal? AmountPerTradeUsd);

    private async Task PutSettingsAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        SettingsRequest? body;
        try
        {
            using var reader = new StreamReader(http.Request.InputStream, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(ct);
            if (raw.Length > 1024)
            {
                await WriteAsync(http, 400, new { error = "Request too large." });
                return;
            }
            body = JsonSerializer.Deserialize<SettingsRequest>(raw, Json);
        }
        catch (JsonException)
        {
            await WriteAsync(http, 400, new { error = "Malformed request." });
            return;
        }

        var amount = body?.AmountPerTradeUsd;
        if (amount is null or <= 0m)
        {
            await WriteAsync(http, 400, new { error = "Send an amount greater than zero." });
            return;
        }

        // Checked server-side too: anything holding the token can call this endpoint.
        var (min, max) = SizeBounds();
        if (amount < min)
        {
            await WriteAsync(http, 400, new { error = $"OKX rejects orders under ${min}." });
            return;
        }
        if (amount > max)
        {
            await WriteAsync(http, 400, new { error = $"Above the per-order limit of ${max}." });
            return;
        }

        // bot_config.fixed_notional_usd is the column EntrySizing reads.
        await configRepo.SetFixedNotionalAsync(link.AccountId, amount.Value, ct);
        log.LogInformation(
            "[ClientApi] Size for {Masked} set to ${Amount}. Applies to the next entry; "
          + "open positions keep the size they were opened with.",
            link.ApiKeyMasked, amount);

        await WriteAsync(http, 200, new { amountPerTradeUsd = amount });
    }

    /* ── /api/status ────────────────────────────────────────────────────── */

    private async Task GetStatusAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        var state = await queries.GetBotStateAsync(link.AccountId, ct);
        var today = await queries.GetTodayAsync(link.AccountId, ct);

        // Balance is read with the account's own key; the rest comes from the bot's book.
        decimal? available = null;
        var creds = await store.GetCredentialsAsync(link.AccountId, ct);
        if (creds is { } c)
            available = await okx.GetAvailableUsdAsync(
                new OkxCreds(c.ApiKey, c.Secret, c.Passphrase), ct);

        await WriteAsync(http, 200, new
        {
            enabled       = state?.Enabled ?? false,
            paperMode     = state?.PaperMode ?? true,
            lastEvalAt    = state?.LastEvalAt,
            availableUsd  = available,
            openPositions = today.OpenPositions,
            pnlTodayUsd   = today.PnlTodayUsd,
            tradesToday   = today.TradesToday,
            note          = await queries.GetWaitingNoteAsync(ct),
        });
    }

    /* ── /api/history ───────────────────────────────────────────────────── */

    /// <summary>
    /// Closed positions read from OKX with the account's own key, so the numbers match the
    /// exchange statement (fees and funding included). They will not tie out against
    /// bot_trades, and positions closed by hand on okx.com appear here.
    /// </summary>
    private async Task GetHistoryAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        var creds = await store.GetCredentialsAsync(link.AccountId, ct);
        if (creds is not { } c)
        {
            await WriteAsync(http, 401, new { error = "This device is no longer linked." });
            return;
        }

        // Only the instrument this bot trades, so history never shows positions it did not open.
        var instId = config.GetValue("ClientApi:HistoryInstId", "SOL-USDT-SWAP");

        var closed = await okx.GetClosedPositionsAsync(
            new OkxCreds(c.ApiKey, c.Secret, c.Passphrase), 100, instId, ct);

        if (closed is null)
        {
            // Kept distinct from an empty history: "could not ask OKX" is not "no trades".
            await WriteAsync(http, 502, new { error = "Could not read your history from OKX." });
            return;
        }

        var wins = closed.Count(p => p.PnlUsd > 0m);

        await WriteAsync(http, 200, new
        {
            netPnlUsd = closed.Sum(p => p.PnlUsd),
            count     = closed.Count,
            // Null, not 0, on an empty history: no trades is not a losing streak.
            winRate   = closed.Count == 0 ? (double?)null : (double)wins / closed.Count,
            trades    = closed.Select(p => new
            {
                side        = p.Side,
                symbol      = p.Symbol,
                closedAt    = p.ClosedAt,
                closeReason = p.CloseReason,
                pnlUsd      = p.PnlUsd,
            }),
        });
    }

    /* ── Helpers ────────────────────────────────────────────────────────── */

    /// <summary>
    /// Resolves the bearer token, or writes 401 and returns null; callers return at once.
    /// The app treats 401 as "show the Connect screen" (e.g. after an unlink elsewhere).
    /// </summary>
    private async Task<ClientLink?> AuthAsync(HttpListenerContext http, CancellationToken ct)
    {
        var header = http.Request.Headers["Authorization"];
        if (header is null || !header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            await WriteAsync(http, 401, new { error = "Not linked." });
            return null;
        }

        var link = await store.GetByTokenAsync(header["Bearer ".Length..].Trim(), ct);
        if (link is null)
        {
            await WriteAsync(http, 401, new { error = "This device is no longer linked." });
            return null;
        }
        return link;
    }

    private static async Task WriteAsync(HttpListenerContext http, int status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        http.Response.StatusCode  = status;
        http.Response.ContentType = "application/json";
        http.Response.ContentLength64 = bytes.Length;
        await http.Response.OutputStream.WriteAsync(bytes);
    }
}
