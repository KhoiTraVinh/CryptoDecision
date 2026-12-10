using System.Collections.Concurrent;

namespace CryptoDecision.BotService.Exchanges;

/// <summary>Internal symbols (BTCUSDT) to OKX instrument ids (BTC-USDT, BTC-USDT-SWAP).</summary>
public static class OkxSymbols
{
    // Splitting needs known quotes; longest first so USDT is not read as USD.
    private static readonly string[] QuoteCurrencies =
        ["USDT", "USDC", "TUSD", "EURT", "DAI", "EUR", "USD", "BTC", "ETH", "OKB"];

    private const string SwapSuffix = "-SWAP";

    /// <summary>Convert an internal symbol (BTCUSDT) to a spot instrument id (BTC-USDT).</summary>
    public static string ToSpotInstId(string symbol)
    {
        var s = (symbol ?? "").Trim().ToUpperInvariant();

        if (s.Length == 0)
            throw new ArgumentException("Symbol is empty.", nameof(symbol));

        if (s.EndsWith(SwapSuffix, StringComparison.Ordinal))
            s = s[..^SwapSuffix.Length];

        if (s.Contains('-'))
            return s;

        foreach (var quote in QuoteCurrencies)
            if (s.Length > quote.Length && s.EndsWith(quote, StringComparison.Ordinal))
                return $"{s[..^quote.Length]}-{quote}";

        throw new ArgumentException(
            $"Cannot split '{s}' into an OKX instrument id: its quote currency is not one of " +
            $"{string.Join(", ", QuoteCurrencies)}. Add it to OkxSymbols or configure the " +
            "symbol as 'BASE-QUOTE' directly.",
            nameof(symbol));
    }

    /// <summary>Convert an internal symbol (BTCUSDT) to the traded perp id (BTC-USDT-SWAP).</summary>
    public static string ToSwapInstId(string symbol)
    {
        var s = (symbol ?? "").Trim().ToUpperInvariant();

        return s.EndsWith(SwapSuffix, StringComparison.Ordinal)
            ? s
            : ToSpotInstId(s) + SwapSuffix;
    }
}

/// <summary>Order size arithmetic against an instrument's lot grid.</summary>
public static class OkxSizing
{
    /// <summary>Round down onto the lot grid; rounding up oversizes entries and over-closes exits.</summary>
    public static decimal FloorToStep(decimal value, decimal step)
    {
        if (step <= 0m) return value;
        return decimal.Floor(value / step) * step;
    }

    /// <summary>Round up onto a step grid, so a long's stop never widens past the configured risk.</summary>
    public static decimal CeilToStep(decimal value, decimal step)
    {
        if (step <= 0m) return value;
        return decimal.Ceiling(value / step) * step;
    }
}

/// <summary>
/// Perp instrument rules, cached for the process lifetime: they change rarely and a REST call
/// per order would add latency. A restart picks up changes.
/// </summary>
public sealed class OkxInstrumentCache(
    OkxSignedClient client,
    ILogger<OkxInstrumentCache> log)
{
    private readonly ConcurrentDictionary<string, OkxInstrument> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Rules for the USDT-margined perpetual swap behind an internal symbol.</summary>
    public async Task<OkxInstrument> GetSwapAsync(string symbol, CancellationToken ct)
    {
        var instId = OkxSymbols.ToSwapInstId(symbol);

        if (_cache.TryGetValue(instId, out var cached))
            return cached;

        // Serialised so a burst of first-time orders makes one request.
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(instId, out cached))
                return cached;

            var found = await client.GetPublicAsync<OkxInstrument>(
                $"/api/v5/public/instruments?instType=SWAP&instId={instId}", ct);

            var instrument = found.FirstOrDefault(i => i.InstId == instId)
                ?? throw new OkxApiException("UNKNOWN_INSTRUMENT",
                    $"OKX lists no perpetual swap '{instId}' (from symbol '{symbol}').");

            if (!instrument.IsLive)
                throw new OkxApiException("INSTRUMENT_NOT_LIVE",
                    $"OKX instrument '{instId}' is in state '{instrument.State}', not live.");

            // Inverse (coin-settled) contracts would invert every P&L calculation here.
            if (!string.Equals(instrument.SettleCcy, instrument.QuoteCcy, StringComparison.OrdinalIgnoreCase))
                throw new OkxApiException("INVERSE_CONTRACT_UNSUPPORTED",
                    $"'{instId}' settles in {instrument.SettleCcy}, not {instrument.QuoteCcy}. " +
                    "This engine only handles linear (quote-settled) perpetuals.");

            _cache[instId] = instrument;

            log.LogInformation(
                "[OKX] Instrument {InstId}: ctVal={CtVal} {CtValCcy} lotSz={Lot} minSz={Min} " +
                "tickSz={Tick} settle={Settle}",
                instId, instrument.ContractValue, instrument.CtValCcy, instrument.LotSize,
                instrument.MinSize, instrument.TickSize, instrument.SettleCcy);

            return instrument;
        }
        finally
        {
            _gate.Release();
        }
    }
}
