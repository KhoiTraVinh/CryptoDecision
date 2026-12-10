namespace CryptoDecision.BotService.Exchanges;

/// <summary>
/// OKX credentials and live-order guard rails. A real order needs both
/// <see cref="EnableLiveTrading"/> and <c>bot_config.paper_mode = false</c>.
/// </summary>
public sealed class OkxOptions
{
    /// <summary>REST host; demo is selected by a header, not a host.</summary>
    public string BaseUrl { get; set; } = "https://www.okx.com";

    /// <summary>Per-instrument leverage. Low keeps the stop far from liquidation (~1/leverage).</summary>
    public decimal Leverage { get; set; } = 3m;

    /// <summary>"isolated" (loss capped at the position's margin) or "cross".</summary>
    public string MarginMode { get; set; } = "isolated";

    public string ApiKey     { get; set; } = "";
    public string ApiSecret  { get; set; } = "";
    public string Passphrase { get; set; } = "";

    /// <summary>Send <c>x-simulated-trading: 1</c> (OKX demo account). Defaults to the safe value.</summary>
    public bool DemoTrading { get; set; } = true;

    /// <summary>Master arm switch: while false no real order is placed.</summary>
    public bool EnableLiveTrading { get; set; } = false;

    /// <summary>Per-order notional ceiling in USD, applied after sizing.</summary>
    public decimal MaxOrderNotionalUsd { get; set; } = 100m;

    /// <summary>Refuse smaller orders with a readable message instead of an exchange dust rejection.</summary>
    public decimal MinOrderNotionalUsd { get; set; } = 5m;

    /// <summary>Fill polls before giving up.</summary>
    public int FillPollAttempts { get; set; } = 12;

    public int FillPollDelayMs { get; set; } = 500;

    public int TimeoutSeconds { get; set; } = 10;

    // ── Maker entries ─────────────────────────────────────────────────────────

    /// <summary>
    /// Enter with a post-only order (~2 bps vs 5 bps taker). Exits stay taker: a stop that waits
    /// for a fill is not a stop.
    /// </summary>
    public bool UseMakerEntries { get; set; } = true;

    /// <summary>Entry rest time is polls x delay; an older fill would enter on stale evidence.</summary>
    public int MakerFillPollAttempts { get; set; } = 60;

    public int MakerFillPollDelayMs { get; set; } = 1_000;

    /// <summary>Ticks behind the touch to rest at; 0 rests at the best bid/ask.</summary>
    public int MakerPriceOffsetTicks { get; set; } = 0;

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ApiSecret)
        && !string.IsNullOrWhiteSpace(Passphrase);

    /// <summary>Null when this config could place a real order, else why not. Credentials are checked by IOkxCredentialSource.</summary>
    public string? DescribeRefusal()
    {
        if (!EnableLiveTrading)
            return "live trading is not armed on this deployment (Okx:EnableLiveTrading is false).";

        if (MaxOrderNotionalUsd <= 0m)
            return $"Okx:MaxOrderNotionalUsd is {MaxOrderNotionalUsd}, so every order would be refused.";

        if (Leverage < 1m || Leverage > 125m)
            return $"Okx:Leverage is {Leverage}, outside the 1-125 range OKX accepts.";

        if (MarginMode is not ("isolated" or "cross"))
            return $"Okx:MarginMode is '{MarginMode}'; it must be 'isolated' or 'cross'.";

        return null;
    }

    /// <summary>Approximate adverse move to liquidation, as a fraction (~1/leverage).</summary>
    public decimal ApproxLiquidationDistance => Leverage > 0m ? 1m / Leverage : 1m;
}
