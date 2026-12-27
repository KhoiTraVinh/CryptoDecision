namespace CryptoDecision.IngestionService.Configuration;

/// <summary>
/// Markets the exchange clients subscribe to, in dashed form ("SOL-USDT"): removing the
/// dash is unambiguous, re-inserting it is not.
/// </summary>
public sealed class MarketSubscriptionSettings
{
    public const string Section = "MarketSubscription";

    /// <summary>
    /// Spot pairs on purpose: the entry thresholds are calibrated on spot notional.
    /// Empty by default because the binder appends to a non-empty array, which would double-subscribe.
    /// </summary>
    public string[] Pairs { get; set; } = [];

    /// <summary>OKX instrument ids (dashed form).</summary>
    public IEnumerable<string> OkxInstIds => Normalised;

    /// <summary>Bybit and Bitget symbols (dash removed).</summary>
    public IEnumerable<string> CompactSymbols =>
        Normalised.Select(p => p.Replace("-", "", StringComparison.Ordinal));

    /// <summary>Throws when nothing is configured; an empty list would ingest nothing and look healthy.</summary>
    public void Validate()
    {
        if (!Normalised.Any())
            throw new InvalidOperationException(
                $"No market pairs configured. Set {Section}:Pairs to at least one pair in dashed " +
                "form, e.g. [\"SOL-USDT\"]. Without it the exchange clients would connect, subscribe " +
                "to nothing, and report healthy while ingesting no data.");
    }

    // Deduplicated: a repeated pair would double-count every trade.
    private IEnumerable<string> Normalised => Pairs
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim().ToUpperInvariant())
        .Distinct(StringComparer.Ordinal);
}
