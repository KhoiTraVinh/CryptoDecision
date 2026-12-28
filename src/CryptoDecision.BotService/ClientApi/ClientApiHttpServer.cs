using System.Net;
using System.Text;
using System.Text.Json;
using CryptoDecision.BotService.Bot;
using CryptoDecision.BotService.Exchanges;
using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.BotService.Strategies;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>
/// The phone app's API, served for every account (the bearer token names which). Public via
/// a TLS-terminating tunnel, so input is hostile and this plain-HTTP port must stay private.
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
    IFlowBarRepository flowRepo,
    FlowStrategyOptions flowTuning,
    PolymarketReadClient poly,
    PolymarketReadSettings polySettings,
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

        // Requests are served one at a time, so the first long Polymarket read is done ahead of them.
        if (polySettings.HasWallet) _ = poly.GetClosedAsync(ct);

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
                if (http is not null)
                    try { await WriteAsync(http, 500, new { error = "Server error." }); }
                    catch { /* client already gone */ }
            }
            finally
            {
                // One line per request, to match a client-side "Failed to fetch".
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

        // The app is a WebView on another origin, so requests are cross-origin.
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

            case ("/api/poly", "GET"):
                await GetPolyAsync(http, ct);
                return;

            default:
                await WriteAsync(http, 404, new { error = "No such endpoint." });
                return;
        }
    }

    /* ── POST /api/link ─────────────────────────────────────────────────── */

    private async Task LinkAsync(HttpListenerContext http, CancellationToken ct)
    {
        var body = await ReadBodyAsync<LinkRequest>(http, maxLength: 4096, ct);
        if (body is null) return;

        var apiKey = body.ApiKey?.Trim();
        var secret = body.SecretKey?.Trim();
        var pass   = body.Passphrase?.Trim();

        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(pass))
        {
            await WriteAsync(http, 400, new { error = "Send apiKey, secretKey and passphrase." });
            return;
        }

        var creds = new OkxCredentials(apiKey, secret, pass);

        // Verify before storing, so failures show while the customer can still fix them.
        var check = await verifier.CheckAsync(creds, ct);
        if (!check.Ok)
        {
            log.LogInformation("[ClientApi] Link refused: {Error}", check.Error);
            await WriteAsync(http, 400, new { error = check.Error });
            return;
        }

        // Refused rather than parked on an account no container trades.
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
            accountId.Value, creds, check.Permissions!, check.Uid, ct);

        // Effective now here; other containers follow on their 15-second TTL.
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

        // Kill switch: effective now here, within the 15-second TTL elsewhere.
        if (link.AccountId == self.Id)
            (credentials as LinkedOkxCredentialSource)?.Invalidate();

        log.LogWarning(
            "[ClientApi] OKX key {Masked} UNLINKED. No further orders will be placed for it.",
            link.ApiKeyMasked);

        await WriteAsync(http, 200, new { ok = true });
    }

    /* ── /api/settings ──────────────────────────────────────────────────── */

    /// <summary>Size bounds; the ceiling is Okx:MaxOrderNotionalUsd, since leverage can exceed the balance.</summary>
    private (decimal Min, decimal Max) SizeBounds()
    {
        var min = config.GetValue("ClientApi:MinAmountUsd", 10m);
        var max = okxOptions.MaxOrderNotionalUsd;
        return (min, max);
    }

    /// <summary>The widest-stop risk profile across active strategies, for the app's max loss/gain.</summary>
    private StrategyRiskProfile? WidestRisk(BotOptions opts)
    {
        StrategyRiskProfile? worst = null;
        foreach (var strat in opts.ActiveStrategies)
        {
            var profile = evaluator.DescribeRisk(strat);
            if (profile is null) continue;
            if (worst is null || profile.StopPct > worst.StopPct) worst = profile;
        }
        return worst;
    }

    private async Task GetSettingsAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        var (min, max) = SizeBounds();
        var opts = await configRepo.GetConfigAsync(link.AccountId, ct);
        var risk = opts is null ? null : WidestRisk(opts);

        await WriteAsync(http, 200, new
        {
            amountPerTradeUsd = opts?.FixedNotionalUsd is > 0m and var a ? a : (decimal?)null,
            minAmountUsd      = min,
            maxAmountUsd      = max,
            stopPct           = risk?.StopPct,
            targetPct         = risk?.TargetPct,
        });
    }

    private sealed record SettingsRequest(decimal? AmountPerTradeUsd);

    private async Task PutSettingsAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        var body = await ReadBodyAsync<SettingsRequest>(http, maxLength: 1024, ct);
        if (body is null) return;

        var amount = body.AmountPerTradeUsd;
        if (amount is null or <= 0m)
        {
            await WriteAsync(http, 400, new { error = "Send an amount greater than zero." });
            return;
        }

        // Checked here too: anything holding the token can call this.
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

        // Balance uses the account's own key; the rest comes from the bot's book.
        var creds     = await store.GetCredentialsAsync(link.AccountId, ct);
        var available = creds is null ? null : await okx.GetAvailableUsdAsync(creds, ct);

        var opts    = await configRepo.GetConfigAsync(link.AccountId, ct);
        var waiting = opts is null
            ? new WaitingNote(null, null)
            : await queries.GetWaitingNoteAsync(
                link.AccountId, opts.ActiveStrategies, opts.CooldownSeconds,
                opts.StopLossBlockMinutes, ct);

        // What the HV trigger reads: trade rate against normal, and the 15-minute volume floor.
        var signal = flowTuning.Signal;
        decimal? volume = null;
        double?  countMultiple = null;
        if (opts is not null)
        {
            try
            {
                var live = await flowRepo.GetLiveFlowAsync(opts.Symbol, signal.CountWindowMinutes, signal.TriggerVenues, ct);
                volume = live.TotalUsd;
                if (await flowRepo.GetTradeCountBaselineAsync(opts.Symbol, signal.TriggerVenues, ct) is { } baseline and > 0)
                    countMultiple = live.TotalCount / (baseline * signal.CountWindowMinutes / 15.0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "[ClientApi] Could not read the live trade rate for status.");
            }
        }

        await WriteAsync(http, 200, new
        {
            enabled            = state?.Enabled ?? false,
            paperMode          = state?.PaperMode ?? true,
            lastEvalAt         = state?.LastEvalAt,
            availableUsd       = available,
            openPositions      = today.OpenPositions,
            pnlTodayUsd        = today.PnlTodayUsd,
            tradesToday        = today.TradesToday,
            note               = waiting.Note,
            nextEntryAt        = waiting.NextEntryAt,
            volume15mUsd       = volume,
            volumeThresholdUsd = signal.MinVolumeUsd,
            tradeCountMultiple = countMultiple,
            tradeCountTrigger  = signal.TradeCountSurgeMultiple > 0 ? signal.TradeCountSurgeMultiple : (double?)null,
            countWindowMinutes = signal.CountWindowMinutes,
        });
    }

    /* ── /api/history ───────────────────────────────────────────────────── */

    /// <summary>Closed positions from OKX with the account's key, matching the exchange statement, not bot_trades.</summary>
    private async Task GetHistoryAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        var creds = await store.GetCredentialsAsync(link.AccountId, ct);
        if (creds is null)
        {
            await WriteAsync(http, 401, new { error = "This device is no longer linked." });
            return;
        }

        // Only the traded instrument.
        var instId = config.GetValue("ClientApi:HistoryInstId", "SOL-USDT-SWAP");

        var result = await okx.GetClosedPositionsAsync(creds, 100, instId, ct);

        if (result.Positions is not { } closed)
        {
            // 424, not 5xx: Cloudflare replaces a 5xx with a page lacking CORS headers.
            await WriteAsync(http, 424, new
            {
                error = result.Error ?? "Could not read your history from OKX.",
            });
            return;
        }

        var wins = closed.Count(p => p.PnlUsd > 0m);

        await WriteAsync(http, 200, new
        {
            netPnlUsd = closed.Sum(p => p.PnlUsd),
            count     = closed.Count,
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

    /* ── /api/poly ──────────────────────────────────────────────────────── */

    /// <summary>
    /// The operator's Polymarket wallet: cash, open positions, and PnL since
    /// <see cref="PolymarketReadSettings.StatsSince"/>, in total and by strategy and game.
    /// Other accounts get 404, which the app reads as "no Polymarket tab".
    /// </summary>
    private async Task GetPolyAsync(HttpListenerContext http, CancellationToken ct)
    {
        var link = await AuthAsync(http, ct);
        if (link is null) return;

        if (link.AccountId != polySettings.AccountId || !polySettings.HasWallet)
        {
            await WriteAsync(http, 404, new { error = "Polymarket is not set up for this account." });
            return;
        }

        // All four in parallel.
        var cashTask      = poly.GetCashAsync(ct);
        var positionsTask = poly.GetPositionsAsync(ct);
        var closedTask    = poly.GetClosedAsync(ct);
        var lastBuyTask   = poly.GetLastBuyAsync(ct);
        await Task.WhenAll(cashTask, positionsTask, closedTask, lastBuyTask);

        var positions = positionsTask.Result;
        var (closed, complete) = closedTask.Result;
        if (positions is null && closed is null)
        {
            // 424, not 5xx (see GetHistoryAsync).
            await WriteAsync(http, 424, new { error = "Could not reach Polymarket. Try again in a minute." });
            return;
        }

        await WriteAsync(http, 200, BuildPoly(
            polySettings, cashTask.Result, positions, closed, complete, lastBuyTask.Result));
    }

    /// <summary>The Poly tab's figures. Static and free of I/O, so it can be run on saved data.</summary>
    internal static object BuildPoly(
        PolymarketReadSettings settings, decimal? cash,
        IReadOnlyList<PolyPosition>? positions, IReadOnlyList<PolyClosed>? closed, bool complete, DateTime? lastBuy)
    {
        var offset = TimeSpan.FromHours(settings.UtcOffsetHours);
        var today  = DateOnly.FromDateTime(DateTime.UtcNow + offset);
        var since  = settings.StatsSinceUtc;

        // Opened since the start only. A token bought again after closing is counted as open, not twice.
        var held = (positions ?? []).Select(p => p.Token).ToHashSet();
        var rows = (closed ?? []).Where(c => c.EntryAt >= since && !held.Contains(c.Token)).ToList();
        var open = positions?.Where(p => p.EntryAt >= since).ToList();

        var groups = rows
            .GroupBy(c => (Strategy: c.Strategy(settings.FavouritesSince), c.Game))
            .Select(g => new
            {
                strategy = g.Key.Strategy,
                game     = g.Key.Game,
                closed   = g.Count(),
                wins     = g.Count(c => c.PnlUsd > 0m),
                costUsd  = g.Sum(c => c.Shares * c.AvgPrice),
                netUsd   = g.Sum(c => c.PnlUsd),
            })
            .OrderBy(g => g.netUsd)
            .ToList();

        // Days with something closed, newest first.
        var days = rows
            .GroupBy(c => (c.CountedAt + offset).Date)
            .OrderByDescending(g => g.Key)
            .Select(g => new
            {
                date    = g.Key.ToString("yyyy-MM-dd"),
                closed  = g.Count(),
                wins    = g.Count(c => c.PnlUsd > 0m),
                netUsd  = g.Sum(c => c.PnlUsd),
            })
            .ToList();

        var realised = rows.Sum(c => c.PnlUsd);
        var openPnl  = open?.Sum(p => p.PnlUsd);

        return new
        {
            wallet            = settings.Wallet[..6] + "…" + settings.Wallet[^4..],
            cashUsd           = cash,
            positionsValueUsd = positions?.Sum(p => p.ValueUsd),
            openCount         = positions?.Count,
            positions         = (positions ?? []).Take(30).Select(p => new
            {
                title = p.Title, outcome = p.Outcome, size = p.Size, avgPrice = p.AvgPrice,
                curPrice = p.CurPrice, valueUsd = p.ValueUsd, pnlUsd = p.PnlUsd,
            }),
            lastBuyAt         = lastBuy,
            since             = settings.StatsSince.ToString("yyyy-MM-dd"),
            windowDays        = today.DayNumber - settings.StatsSince.DayNumber + 1,
            realisedUsd       = closed is null ? (decimal?)null : realised,
            openPnlUsd        = openPnl,
            netUsd            = closed is null || openPnl is null ? (decimal?)null : realised + openPnl,
            closedCount       = closed is null ? (int?)null : rows.Count,
            winCount          = closed is null ? (int?)null : rows.Count(c => c.PnlUsd > 0m),
            groups,
            favourites        = rows
                .Where(c => c.Strategy(settings.FavouritesSince) == "favourites")
                .OrderByDescending(c => c.EntryAt)
                .Take(60)
                .Select(c => new
                {
                    title = c.Title, outcome = c.Outcome, at = c.EntryAt,
                    costUsd = c.Shares * c.AvgPrice, pnlUsd = c.PnlUsd,
                }),
            days,
            // Set when the page cap stopped the read short of the window.
            completeFrom      = !complete && closed is { Count: > 0 } ? closed[^1].At : (DateTime?)null,
        };
    }

    /* ── Helpers ────────────────────────────────────────────────────────── */

    /// <summary>Resolves the bearer token, or writes 401 (the app's "show Connect") and returns null.</summary>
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

    /// <summary>
    /// The JSON body, or null after writing a 400. Bounded because the endpoint is public and
    /// /api/link takes no token.
    /// </summary>
    private static async Task<T?> ReadBodyAsync<T>(HttpListenerContext http, int maxLength, CancellationToken ct)
        where T : class
    {
        using var reader = new StreamReader(http.Request.InputStream, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync(ct);

        if (raw.Length > maxLength)
        {
            await WriteAsync(http, 400, new { error = "Request too large." });
            return null;
        }

        T? body = null;
        try { body = JsonSerializer.Deserialize<T>(raw, Json); }
        catch (JsonException) { /* answered below */ }

        if (body is null) await WriteAsync(http, 400, new { error = "Malformed request." });
        return body;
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
