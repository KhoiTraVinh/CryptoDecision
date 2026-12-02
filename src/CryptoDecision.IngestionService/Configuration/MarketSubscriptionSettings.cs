namespace CryptoDecision.IngestionService.Configuration;

/// <summary>
/// Which markets the exchange WebSocket clients subscribe to; a config edit and a restart,
/// not a rebuild.
///
/// Pairs are configured in dashed form — "SOL-USDT" — because removing the dash is
/// unambiguous and putting one back is not: "BTCUSDT" could be BTC/USDT or BTCU/SDT to
/// anything without a list of quote currencies.
/// </summary>
public sealed class MarketSubscriptionSettings
{
    public const string Section = "MarketSubscription";

    /// <summary>
    /// Pairs in dashed form, e.g. ["SOL-USDT"].
    ///
    /// These are SPOT instruments while the bot trades the perpetual. Every flow threshold
    /// the entry rule is calibrated on is spot notional, so switching this list to the swap
    /// would invalidate that calibration; it is not a defect to fix by editing the list.
    ///
    /// Empty by default, and it has to stay that way: the configuration binder
    /// <em>appends</em> to a non-empty collection, so a default plus a config value would
    /// subscribe twice and double-count every trade. BinanceSettings.Streams is empty for
    /// the same reason.
    /// </summary>
    public string[] Pairs { get; set; } = [];

    /// <summary>OKX instrument ids — the dashed form, used verbatim.</summary>
    public IEnumerable<string> OkxInstIds => Normalised;

    /// <summary>Bybit symbols — the dashed form with the dash removed.</summary>
    public IEnumerable<string> BybitSymbols =>
        Normalised.Select(p => p.Replace("-", "", StringComparison.Ordinal));

    /// <summary>
    /// Throw if nothing is configured. An empty list would connect, subscribe to nothing
    /// and stay green while ingesting no data; failing at startup is the visible version.
    /// </summary>
    public void Validate()
    {
        if (!Normalised.Any())
            throw new InvalidOperationException(
                $"No market pairs configured. Set {Section}:Pairs to at least one pair in dashed " +
                "form, e.g. [\"SOL-USDT\"]. Without it the exchange clients would connect, subscribe " +
                "to nothing, and report healthy while ingesting no data.");
    }

    /// <summary>
    /// Deduplicated: a repeated pair is a repeated subscription, and every trade on it
    /// would be counted twice.
    /// </summary>
    private IEnumerable<string> Normalised => Pairs
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim().ToUpperInvariant())
        .Distinct(StringComparer.Ordinal);
}
