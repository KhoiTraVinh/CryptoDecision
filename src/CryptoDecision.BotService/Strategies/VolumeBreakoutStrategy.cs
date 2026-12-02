using System.Globalization;
using System.Text.Json;
using CryptoDecision.BotService.Bot;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Strategies;

/// <summary>
/// Buys an up bar on extreme volume inside a 14-day uptrend, with an asymmetric bracket:
/// a stop at <see cref="VolumeBreakoutOptions.StopAtrMultiple"/> x ATR and a target at
/// <see cref="VolumeBreakoutOptions.TargetRiskMultiple"/> x that stop. Most trades lose 1R;
/// the ones that reach the target pay 5R. Rule: <see cref="VolumeBreakoutScorer"/>.
///
/// Backtest (Binance 15m, 2020-09 to 2026-12, stop checked before target inside a bar,
/// 0.12% cost + funding): win rate 27/32/44% on SOL/BTC/ETH against ~19% needed, target
/// actually touched on 26/26/34% of trades. Every stop 3-5 ATR x target 3-8R cell was
/// positive on all three coins. Executed on OKX 5m prices over two years: 30% won, 18% needed.
///
/// Reads Binance USDⓈ-M futures klines over public REST rather than flow_bars_15m: the rule
/// needs 14 unbroken days of history, and the local tables have gaps whenever the box is
/// off. Orders still go to OKX; the two perpetual books move together.
/// </summary>
public sealed class VolumeBreakoutStrategy(
    IHttpClientFactory              httpFactory,
    VolumeBreakoutOptions           tuning,
    ILogger<VolumeBreakoutStrategy> log) : ITradingStrategy
{
    public const string StrategyName   = "VOLUME_BREAKOUT";
    public const string HttpClientName = "binance-futures";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<KlineBar> _bars = [];
    private DateTime _fetchedForBar = DateTime.MinValue;
    private DateTime _lastEnteredBar = DateTime.MinValue;
    private string   _lastAbstainCode = "";

    public string Name => tuning.Name;

    public int? MaxHoldMinutes => (int)Math.Round(tuning.HoldHours * 60.0);

    public bool TradesHighVolume => true;

    public string DescribeRule() =>
        $"LONG when a closed 15m bar on Binance {tuning.FuturesSymbol ?? "<bot symbol>"} futures " +
        $"is up, trades >= {tuning.Signal.SpikeSigma:F1}σ above its 7-day log-volume baseline, " +
        $"and price is above where it was 14 days ago. Stop {tuning.StopAtrMultiple:F1} x ATR " +
        $"(floor {tuning.MinStopPct:P1}), target {tuning.TargetRiskMultiple:F1}R, hold at most " +
        $"{tuning.HoldHours:F0}h. One position at a time. Expect about one signal a month; " +
        "most trades lose 1R and the winners pay the target.";

    /// <summary>Reported at the stop floor, the narrowest this strategy can place.</summary>
    public StrategyRiskProfile? DescribeRisk(BotOptions opts) =>
        new(Name, tuning.MinStopPct, tuning.MinStopPct * (decimal)tuning.TargetRiskMultiple,
            $"ATR geometry: stop {tuning.StopAtrMultiple:F1} x 15m ATR, floored at " +
            $"{tuning.MinStopPct:P1}; target {tuning.TargetRiskMultiple:F1}x the stop.");

    public async Task<EntryDecision> EvaluateEntryAsync(StrategyContext ctx, CancellationToken ct)
    {
        var opts = ctx.Options;

        try
        {
            // One position at a time: the backtest never overlapped its own trades.
            if (ctx.OpenTrades.Any(t => string.Equals(t.Strategy, Name, StringComparison.OrdinalIgnoreCase)))
                return Refuse("ALREADY_IN_POSITION",
                    $"{Name} already holds a position; it takes one at a time.");

            var symbol = tuning.FuturesSymbol ?? opts.Symbol;
            var now    = DateTime.UtcNow;

            // Give the exchange a moment to finalise the bar that has just closed.
            var sinceClose = now - Buckets.FloorUtc(now);
            if (sinceClose < TimeSpan.FromSeconds(10))
                return Refuse("BAR_SETTLING", "The 15m bar closed seconds ago; reading it next cycle.");

            var bars    = await GetBarsAsync(symbol, now, ct);
            var verdict = VolumeBreakoutScorer.Score(bars, now, tuning.Signal);

            if (!verdict.Actionable)
            {
                LogAbstention(verdict.AbstainCode, verdict.Reason);
                return new EntryDecision(false, Rationale: $"{verdict.AbstainCode}: {verdict.Reason}", Flow: verdict);
            }

            // The signal stays readable for the whole next bar; take it once.
            var signalBar = bars.Where(b => b.OpenTime + VolumeBreakoutScorer.BarWidth <= now)
                                .Select(b => b.OpenTime).Max();
            if (signalBar == _lastEnteredBar)
                return Refuse("SIGNAL_ALREADY_TAKEN",
                    $"The {signalBar:HH:mm} bar's signal was already acted on.");

            if (VolumeBreakoutScorer.AtrPct(bars, now, tuning.AtrBars) is not { } atr)
                return Refuse("NO_ATR", $"Fewer than {tuning.AtrBars + 1} closed bars to measure ATR.");

            var geometry = AtrGeometry(ctx.CurrentPrice, atr);
            _lastEnteredBar = signalBar;

            log.LogWarning(
                "[VolBreakout] {Symbol} LONG — {Reason} ATR {Atr:P2}: stop {Stop:P2}, target {Target:P2} " +
                "({R:F1}R), hold at most {Hold:F0}h.",
                opts.Symbol, verdict.Reason, atr, geometry.StopPct, geometry.TargetPct,
                tuning.TargetRiskMultiple, tuning.HoldHours);

            return new EntryDecision(
                Pass:      true,
                Side:      "LONG",
                Rationale: verdict.Reason,
                Composite: (decimal)Math.Round(verdict.AggregateZ, 4),
                Geometry:  geometry,
                Flow:      verdict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the data there is no reason to enter.
            log.LogError(ex, "[VolBreakout] Entry evaluation failed for {Symbol}; refusing.", opts.Symbol);
            return new EntryDecision(
                false,
                Rationale: $"EVALUATION_FAILED: {ex.Message}",
                Flow:      FlowVerdict.Abstain("EVALUATION_FAILED", ex.Message));
        }
    }

    /// <summary>
    /// Exit on the stop and target stored at entry; the hold limit is applied by
    /// StrategyEvaluator from <see cref="MaxHoldMinutes"/>. No dynamic widening: the rule
    /// was measured on fixed levels. Both levels also rest on the exchange, so they still
    /// fire while the bot is down.
    /// </summary>
    public Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, CancellationToken ct)
    {
        var isLong = trade.Side != "SHORT";

        // Without stored levels, fall back to the configured percentages.
        var stop   = trade.StopPrice   ?? (isLong ? trade.EntryPrice * (1m - opts.StopLossPct)   : trade.EntryPrice * (1m + opts.StopLossPct));
        var target = trade.TargetPrice ?? (isLong ? trade.EntryPrice * (1m + opts.TakeProfitPct) : trade.EntryPrice * (1m - opts.TakeProfitPct));

        if (isLong ? currentPrice <= stop : currentPrice >= stop)
            return Task.FromResult(new ExitDecision(true, "SL", currentPrice));

        if (isLong ? currentPrice >= target : currentPrice <= target)
            return Task.FromResult(new ExitDecision(true, "TP", currentPrice));

        return Task.FromResult(new ExitDecision(false, null, currentPrice));
    }

    private StopGeometry AtrGeometry(decimal entry, double atrPct)
    {
        var stopPct   = Math.Max((decimal)(atrPct * tuning.StopAtrMultiple), tuning.MinStopPct);
        var targetPct = stopPct * (decimal)tuning.TargetRiskMultiple;

        var fee     = tuning.RoundTripFeeRate;
        var netWin  = targetPct - fee;
        var netLoss = stopPct + fee;

        return new StopGeometry(
            StopPct:     stopPct,
            TargetPct:   targetPct,
            StopPrice:   entry * (1m - stopPct),
            TargetPrice: entry * (1m + targetPct),
            AtrPctUsed:  atrPct * 100.0,
            RewardRisk:  netLoss > 0m ? netWin / netLoss : 0m,
            Basis:       $"{tuning.StopAtrMultiple:F1} x 15m ATR, {tuning.TargetRiskMultiple:F1}R target");
    }

    /// <summary>
    /// Klines for the symbol, refetched only once a new bar has closed since the last fetch,
    /// so the API is called about once per 15 minutes however often the bot evaluates.
    /// </summary>
    private async Task<IReadOnlyList<KlineBar>> GetBarsAsync(string symbol, DateTime now, CancellationToken ct)
    {
        var lastClosedOpen = Buckets.FloorUtc(now) - VolumeBreakoutScorer.BarWidth;
        if (_fetchedForBar == lastClosedOpen && _bars.Count > 0) return _bars;

        await _gate.WaitAsync(ct);
        try
        {
            if (_fetchedForBar == lastClosedOpen && _bars.Count > 0) return _bars;

            var limit = Math.Max(Math.Max(tuning.Signal.BaselineBars, tuning.Signal.TrendBars), tuning.AtrBars) + 50;
            var http  = httpFactory.CreateClient(HttpClientName);

            using var resp = await http.GetAsync(
                $"/fapi/v1/klines?symbol={symbol}&interval=15m&limit={Math.Min(limit, 1500)}", ct);
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            // [openTime, open, high, low, close, volume, closeTime, quoteVolume, ...]
            static decimal D(JsonElement e) => decimal.Parse(e.GetString()!, CultureInfo.InvariantCulture);

            var bars = doc.RootElement.EnumerateArray()
                .Select(k => new KlineBar(
                    DateTimeOffset.FromUnixTimeMilliseconds(k[0].GetInt64()).UtcDateTime,
                    D(k[2]), D(k[3]), D(k[4]), D(k[7])))
                .ToList();

            _bars          = bars;
            _fetchedForBar = lastClosedOpen;
            return bars;
        }
        finally { _gate.Release(); }
    }

    private EntryDecision Refuse(string code, string message)
    {
        LogAbstention(code, message);
        return new EntryDecision(false, Rationale: $"{code}: {message}", Flow: FlowVerdict.Abstain(code, message));
    }

    /// <summary>Logs an abstention at Information when its reason changes, at Debug otherwise.</summary>
    private void LogAbstention(string code, string reason)
    {
        if (code == _lastAbstainCode)
        {
            log.LogDebug("[VolBreakout] still {Code}: {Reason}", code, reason);
            return;
        }

        log.LogInformation("[VolBreakout] no entry — {Code}: {Reason}", code, reason);
        _lastAbstainCode = code;
    }
}

/// <summary>Everything <see cref="VolumeBreakoutStrategy"/> can be tuned by.</summary>
public sealed class VolumeBreakoutOptions
{
    public const string Section = "VolumeBreakout";

    /// <summary>Must match an entry in bot_config.active_strategies.</summary>
    public string Name { get; set; } = VolumeBreakoutStrategy.StrategyName;

    /// <summary>Binance futures symbol the signal is read from. Null uses bot_config.symbol.</summary>
    public string? FuturesSymbol { get; set; }

    public VolumeBreakoutSignal Signal { get; set; } = new();

    /// <summary>Closed 15m bars the ATR is averaged over. 96 = 24 hours.</summary>
    public int AtrBars { get; set; } = 96;

    /// <summary>
    /// Stop distance in ATRs. 4 sits in the middle of the 3-5 band that was positive on every
    /// coin; narrower stops (2 ATR) still won but gave up a third of the edge to noise.
    /// </summary>
    public double StopAtrMultiple { get; set; } = 4.0;

    /// <summary>
    /// Target as a multiple of the stop. At 5R the break-even win rate is ~19% after costs;
    /// the measured rate was 27-44%.
    /// </summary>
    public double TargetRiskMultiple { get; set; } = 5.0;

    /// <summary>
    /// Floor under the stop, as a fraction of entry: below this the round-trip cost is a
    /// large share of 1R.
    /// </summary>
    public decimal MinStopPct { get; set; } = 0.008m;

    /// <summary>Hours a position may stay open before it is closed. 168 = the backtested 7 days.</summary>
    public double HoldHours { get; set; } = 168.0;

    /// <summary>Round-trip cost assumed for the reward:risk figure.</summary>
    public decimal RoundTripFeeRate { get; set; } = TradingCosts.TakerRoundTrip;
}
