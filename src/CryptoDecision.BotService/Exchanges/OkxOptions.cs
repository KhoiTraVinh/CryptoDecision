namespace CryptoDecision.BotService.Exchanges;

/// <summary>
/// Credentials and guard rails for live order placement on OKX.
///
/// A real order needs two switches: <see cref="EnableLiveTrading"/> (deployment config) and
/// <c>bot_config.paper_mode = false</c> (database). One careless UPDATE alone cannot start
/// spending money on a deployment never provisioned for it.
/// </summary>
public sealed class OkxOptions
{
    /// <summary>REST host. Same host serves live and demo; demo is selected by a header.</summary>
    public string BaseUrl { get; set; } = "https://www.okx.com";

    /// <summary>
    /// Leverage applied per instrument before the first order. Kept low so the stop sits far
    /// from liquidation (roughly 1/leverage away).
    /// </summary>
    public decimal Leverage { get; set; } = 3m;

    /// <summary>
    /// Margin mode: "isolated" or "cross". Isolated caps a position's loss at its own margin;
    /// cross puts the whole balance behind every position.
    /// </summary>
    public string MarginMode { get; set; } = "isolated";

    public string ApiKey     { get; set; } = "";
    public string ApiSecret  { get; set; } = "";
    public string Passphrase { get; set; } = "";

    /// <summary>
    /// Send <c>x-simulated-trading: 1</c>, routing orders to OKX's demo account. Defaults to
    /// true, so forgetting to set it is safe.
    /// </summary>
    public bool DemoTrading { get; set; } = true;

    /// <summary>
    /// Master arm switch. While false no order is placed under any bot_config setting, and
    /// the bot refuses to start out of paper mode.
    /// </summary>
    public bool EnableLiveTrading { get; set; } = false;

    /// <summary>
    /// Ceiling on one order's notional in USD, applied after sizing: the backstop against a
    /// mistyped capital or amount.
    /// </summary>
    public decimal MaxOrderNotionalUsd { get; set; } = 100m;

    /// <summary>
    /// Refuse an order whose notional is below this, with a readable message instead of an
    /// exchange dust rejection.
    /// </summary>
    public decimal MinOrderNotionalUsd { get; set; } = 5m;

    /// <summary>How many times to poll an order for its fill before giving up.</summary>
    public int FillPollAttempts { get; set; } = 12;

    /// <summary>Delay between fill polls, in milliseconds.</summary>
    public int FillPollDelayMs { get; set; } = 500;

    /// <summary>Per-request timeout for the OKX REST API, in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 10;

    // ── Maker entries ─────────────────────────────────────────────────────────

    /// <summary>
    /// Enter by resting a post-only order instead of crossing the spread: roughly 2 bps maker
    /// versus 5 bps taker per side. Some signals are missed because nobody fills the order.
    /// Exits stay taker — a stop that waits for a fill is not a stop.
    /// </summary>
    public bool UseMakerEntries { get; set; } = true;

    /// <summary>
    /// How long an entry order may rest, as polls × delay (60 × 1000ms = one minute). An
    /// older fill would be entering on stale evidence; the next cycle re-decides instead.
    /// </summary>
    public int MakerFillPollAttempts { get; set; } = 60;

    /// <summary>Delay between polls while an entry order rests, in milliseconds.</summary>
    public int MakerFillPollDelayMs { get; set; } = 1_000;

    /// <summary>
    /// Ticks away from the touch to rest at, on the passive side. 0 rests at the best bid/ask,
    /// the highest fill probability that is still maker.
    /// </summary>
    public int MakerPriceOffsetTicks { get; set; } = 0;

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ApiSecret)
        && !string.IsNullOrWhiteSpace(Passphrase);

    /// <summary>
    /// Null when this configuration could place a real order; otherwise why not. Credentials
    /// are checked separately by IOkxCredentialSource, since with the client API on these
    /// fields are expected to be empty.
    /// </summary>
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

    /// <summary>
    /// Adverse move that would liquidate a position, as a fraction: roughly 1/leverage on
    /// isolated margin. Approximate; used to keep the stop well clear of it.
    /// </summary>
    public decimal ApproxLiquidationDistance => Leverage > 0m ? 1m / Leverage : 1m;
}
