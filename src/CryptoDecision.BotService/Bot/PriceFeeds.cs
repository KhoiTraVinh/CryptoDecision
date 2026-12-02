using System.Net.Http.Json;
using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.Bot;

/// <summary>A source of the current price for a symbol.</summary>
public interface IPriceFeed
{
    /// <summary>Venue this feed reports, matching BotOptions.Exchange.</summary>
    string Venue { get; }

    /// <summary>Current price, or null when the feed is unavailable this cycle.</summary>
    Task<decimal?> GetPriceAsync(string symbol, CancellationToken ct);
}

/// <summary>Binance public ticker; the paper-mode default.</summary>
public sealed class BinancePriceFeed(
    IHttpClientFactory httpFactory,
    ILogger<BinancePriceFeed> log) : IPriceFeed
{
    public string Venue => "BINANCE";

    public async Task<decimal?> GetPriceAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var http = httpFactory.CreateClient("binance-public");
            var resp = await http.GetFromJsonAsync<BinancePriceTicker>(
                $"/api/v3/ticker/price?symbol={symbol}", ct);
            return resp?.Price;
        }
        // The client's own timeout, not the caller's cancellation: see the OKX feed.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(
                "[Price] Binance ticker for {Symbol} timed out on the client's own deadline. " +
                "No price this cycle.", symbol);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("[Price] Binance ticker for {Symbol} failed: {Err}", symbol, ex.Message);
            return null;
        }
    }
}

/// <summary>
/// OKX perpetual swap ticker — the book live orders are matched against. Not spot: a perp
/// trades at a basis to spot, and every threshold derived from this price is compared
/// against fills on the swap book.
/// </summary>
public sealed class OkxPriceFeed(
    OkxTradingClient trading,
    ILogger<OkxPriceFeed> log) : IPriceFeed
{
    public string Venue => OkxOrderEngine.ExchangeName;

    public async Task<decimal?> GetPriceAsync(string symbol, CancellationToken ct)
    {
        try
        {
            return await trading.GetLastPriceAsync(OkxSymbols.ToSwapInstId(symbol), ct);
        }
        // HttpClient.Timeout raises TaskCanceledException, an OperationCanceledException,
        // which the filter below excludes. Uncaught, it escapes into the loop's handler and
        // is misreported as the evaluation cycle overrunning its budget. An un-cancelled
        // `ct` is what tells the client's own deadline apart from shutdown or the cycle
        // deadline.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(
                "[Price] OKX ticker for {Symbol} timed out on the client's own deadline. " +
                "No price this cycle; the cycle itself is unaffected.", symbol);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("[Price] OKX ticker for {Symbol} failed: {Err}", symbol, ex.Message);
            return null;
        }
    }
}

/// <summary>
/// Picks the price feed that matches where orders are going. Entry, stop, target and P&amp;L
/// are all arithmetic on this one number, so it must come from the book the trade fills on;
/// venues diverge most exactly when a stop matters. Paper mode keeps whatever venue the
/// configuration names.
/// </summary>
public sealed class PriceFeedResolver
{
    private readonly IReadOnlyDictionary<string, IPriceFeed> _feeds;
    private readonly IPriceFeed _fallback;
    private readonly ILogger<PriceFeedResolver> _log;

    public PriceFeedResolver(
        IEnumerable<IPriceFeed> feeds,
        BinancePriceFeed fallback,
        ILogger<PriceFeedResolver> log)
    {
        _feeds    = feeds.ToDictionary(f => f.Venue, StringComparer.OrdinalIgnoreCase);
        _fallback = fallback;
        _log      = log;

        _log.LogInformation("[Price] Feeds available: [{Venues}]", string.Join(", ", _feeds.Keys));
    }

    public async Task<decimal?> GetPriceAsync(BotOptions opts, CancellationToken ct)
    {
        var venue = (opts.Exchange ?? "").Trim();

        if (!_feeds.TryGetValue(venue, out var feed))
        {
            _log.LogWarning(
                "[Price] No feed for venue '{Venue}', falling back to {Fallback}. " +
                "Prices will not match the venue orders are placed on.",
                venue, _fallback.Venue);
            feed = _fallback;
        }

        var price = await feed.GetPriceAsync(opts.Symbol, ct);

        // A missing price is a normal transient outcome, but for a live position it
        // means no exit was evaluated this cycle — worth saying out loud rather than
        // returning a silent null.
        if (price is null && !opts.PaperMode)
            _log.LogWarning(
                "[Price] {Venue} returned no price for {Symbol}. No exits were evaluated this " +
                "cycle; open positions rely on their exchange-side stop until the feed recovers.",
                feed.Venue, opts.Symbol);

        return price;
    }
}

internal sealed record BinancePriceTicker(string Symbol, decimal Price);
