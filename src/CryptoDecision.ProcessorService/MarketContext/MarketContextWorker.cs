using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.ProcessorService.MarketContext;

/// <summary>
/// Polls public exchange endpoints for what the trade feed does not show: order-book depth every
/// 20 s, funding, open interest and OKX liquidations every minute. Research only: no strategy
/// reads it, so every failure is logged and the round goes on.
/// </summary>
public sealed class MarketContextWorker(
    MarketContextRepository repository,
    IOptions<MarketContextSettings> settings,
    ILogger<MarketContextWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(20);
    private const int TicksPerMinute = 3;
    private const int TicksPerHour = 60 * TicksPerMinute;

    private readonly HttpClient _http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private readonly Dictionary<string, int> _written = [];
    private readonly HashSet<string> _failing = [];
    private readonly ConcurrentDictionary<string, decimal> _okxContractSize = [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var coins = settings.Value.Coins;
        if (coins.Length == 0)
        {
            logger.LogInformation("Market context off (MarketContext:Coins is empty)");
            return;
        }

        logger.LogInformation("Collecting order-book depth, funding, open interest and liquidations for {Coins}", string.Join(", ", coins));

        using var timer = new PeriodicTimer(Tick);
        for (var tick = 0; ; tick++)
        {
            // Sources run side by side, so a slow venue delays neither the others nor their timestamps.
            var work = new List<Task>();
            foreach (var coin in coins)
            {
                var symbol = coin + "USDT";
                work.Add(TryAsync($"BINANCE book {coin}", () => BookAsync(symbol, "BINANCE", $"https://api.binance.com/api/v3/depth?symbol={symbol}&limit=500", ct), ct));
                work.Add(TryAsync($"BINANCE_PERP book {coin}", () => BookAsync(symbol, "BINANCE_PERP", $"https://fapi.binance.com/fapi/v1/depth?symbol={symbol}&limit=500", ct), ct));

                if (tick % TicksPerMinute != 0) continue;
                work.Add(TryAsync($"BINANCE_PERP funding/OI {coin}", () => BinanceAsync(symbol, ct), ct));
                work.Add(TryAsync($"BYBIT_PERP funding/OI {coin}", () => BybitAsync(symbol, ct), ct));
                work.Add(TryAsync($"OKX_PERP funding/OI {coin}", () => OkxAsync(coin, symbol, ct), ct));
                work.Add(TryAsync($"OKX_PERP liquidations {coin}", () => OkxLiquidationsAsync(coin, symbol, ct), ct));
            }
            await Task.WhenAll(work);

            if (tick > 0 && tick % TicksPerHour == 0) LogSummary();
            if (!await timer.WaitForNextTickAsync(ct)) return;
        }
    }

    private async Task<int> BookAsync(string symbol, string exchange, string url, CancellationToken ct)
    {
        using var doc = await GetAsync(url, ct);
        return await repository.InsertAsync(symbol, exchange, DateTimeOffset.UtcNow, BookDepth.FromBinance(doc.RootElement), ct);
    }

    private async Task<int> BinanceAsync(string symbol, CancellationToken ct)
    {
        using var premium = await GetAsync($"https://fapi.binance.com/fapi/v1/premiumIndex?symbol={symbol}", ct);
        using var open    = await GetAsync($"https://fapi.binance.com/fapi/v1/openInterest?symbol={symbol}", ct);
        var p = premium.RootElement;
        return await repository.InsertAsync(new PerpContext(symbol, "BINANCE_PERP", DateTimeOffset.UtcNow,
            Dec(p, "lastFundingRate"), Dec(open.RootElement, "openInterest"), Dec(p, "markPrice"), Dec(p, "indexPrice")), ct);
    }

    private async Task<int> BybitAsync(string symbol, CancellationToken ct)
    {
        using var doc = await GetAsync($"https://api.bybit.com/v5/market/tickers?category=linear&symbol={symbol}", ct);
        var t = doc.RootElement.GetProperty("result").GetProperty("list")[0];
        // "openInterest" counts both sides; the single-sided figure is the one the other venues report.
        return await repository.InsertAsync(new PerpContext(symbol, "BYBIT_PERP", DateTimeOffset.UtcNow,
            Dec(t, "fundingRate"), Dec(t, "singleOpenInterest"), Dec(t, "markPrice"), Dec(t, "indexPrice")), ct);
    }

    private async Task<int> OkxAsync(string coin, string symbol, CancellationToken ct)
    {
        using var funding = await GetAsync($"https://www.okx.com/api/v5/public/funding-rate?instId={coin}-USDT-SWAP", ct);
        using var open    = await GetAsync($"https://www.okx.com/api/v5/public/open-interest?instType=SWAP&instId={coin}-USDT-SWAP", ct);
        return await repository.InsertAsync(new PerpContext(symbol, "OKX_PERP", DateTimeOffset.UtcNow,
            Dec(funding.RootElement.GetProperty("data")[0], "fundingRate"),
            Dec(open.RootElement.GetProperty("data")[0], "oiCcy"), null, null), ct);
    }

    /// <summary>
    /// Everything since the newest stored liquidation (an hour on the first run), paging back through
    /// bursts. OKX keeps days of history, so a restart leaves no gap.
    /// </summary>
    private async Task<int> OkxLiquidationsAsync(string coin, string symbol, CancellationToken ct)
    {
        if (!_okxContractSize.TryGetValue(coin, out var size))
        {
            using var doc = await GetAsync($"https://www.okx.com/api/v5/public/instruments?instType=SWAP&instId={coin}-USDT-SWAP", ct);
            size = Dec(doc.RootElement.GetProperty("data")[0], "ctVal");
            _okxContractSize[coin] = size;
        }

        var since = await repository.LastLiquidationAsync(symbol, "OKX_PERP", ct) ?? DateTimeOffset.UtcNow.AddHours(-1);
        var rows = new List<Liquidation>();
        long? before = null;

        for (var page = 0; page < 30; page++)
        {
            using var doc = await GetAsync(
                $"https://www.okx.com/api/v5/public/liquidation-orders?instType=SWAP&uly={coin}-USDT&state=filled&limit=100" +
                (before is { } b ? $"&after={b}" : ""), ct);

            var found = doc.RootElement.GetProperty("data").EnumerateArray()
                .Where(i => i.GetProperty("instId").GetString() == $"{coin}-USDT-SWAP")
                .SelectMany(i => i.GetProperty("details").EnumerateArray())
                .Select(d => new Liquidation(symbol, "OKX_PERP",
                    DateTimeOffset.FromUnixTimeMilliseconds((long)Dec(d, "ts")),
                    // The order that closed it: a sell closes a long.
                    d.GetProperty("side").GetString() == "sell" ? "LONG" : "SHORT",
                    Dec(d, "bkPx"), Dec(d, "sz") * size))
                .ToList();
            if (found.Count == 0) break;

            rows.AddRange(found.Where(r => r.At >= since));
            var oldest = found.Min(r => r.At);
            if (oldest <= since) break;
            before = oldest.ToUnixTimeMilliseconds();
        }

        return await repository.InsertAsync(rows, ct);
    }

    /// <summary>Counts what was written; logs a failure once, until that source works again.</summary>
    private async Task TryAsync(string source, Func<Task<int>> read, CancellationToken ct)
    {
        try
        {
            var rows = await read();
            bool recovered;
            lock (_written)
            {
                _written[source] = _written.GetValueOrDefault(source) + rows;
                recovered = _failing.Remove(source);
            }
            if (recovered) logger.LogInformation("Market context: {Source} works again", source);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            bool first;
            lock (_written) first = _failing.Add(source);
            if (first) logger.LogWarning("Market context: {Source} failed, retrying every round: {Error}", source, ex.Message);
        }
    }

    private void LogSummary()
    {
        lock (_written)
        {
            logger.LogInformation("Market context, rows written in the last hour: {Rows}. Failing now: {Failing}",
                string.Join(", ", _written.OrderBy(w => w.Key).Select(w => $"{w.Key} {w.Value}")),
                _failing.Count == 0 ? "none" : string.Join(", ", _failing));
            _written.Clear();
        }
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static decimal Dec(JsonElement e, string name) =>
        decimal.Parse(e.GetProperty(name).GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}

public sealed class MarketContextSettings
{
    public const string Section = "MarketContext";

    /// <summary>Coins to collect, quoted in USDT, e.g. ["SOL"]. Empty = off.</summary>
    public string[] Coins { get; set; } = [];
}
