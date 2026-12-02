using CryptoDecision.BotService.Strategies;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>
/// Resolves ITradingStrategy by name and delegates to it. Also supplies the live price from
/// the venue orders go to, and applies the hold-time exits that are common to all strategies.
/// </summary>
public sealed class StrategyEvaluator
{
    private readonly IReadOnlyDictionary<string, ITradingStrategy> _strategies;
    private readonly PriceFeedResolver _prices;
    private readonly IOrderEngine _orderEngine;
    private readonly ILogger<StrategyEvaluator> _log;

    /// <summary>
    /// Strategy names already reported as owning open positions with no implementation.
    /// Reported once each rather than every cycle.
    /// </summary>
    private readonly HashSet<string> _orphanedStrategiesReported =
        new(StringComparer.OrdinalIgnoreCase);

    public StrategyEvaluator(
        IEnumerable<ITradingStrategy> strategies,
        PriceFeedResolver             prices,
        IOrderEngine                  orderEngine,
        ILogger<StrategyEvaluator>    log)
    {
        // Duplicate names throw here, at startup.
        _strategies  = strategies.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        _prices      = prices;
        _orderEngine = orderEngine;
        _log         = log;

        _log.LogInformation("[StrategyEvaluator] Registered strategies: [{Names}]",
            string.Join(", ", _strategies.Keys));
    }

    /// <summary>
    /// The exit geometry a named strategy will place, or null when it is not registered or
    /// expresses none. Used by the startup risk gate.
    /// </summary>
    public StrategyRiskProfile? DescribeRisk(string strategy, BotOptions opts) =>
        _strategies.TryGetValue(strategy, out var impl) ? impl.DescribeRisk(opts) : null;

    /// <summary>Whether a named strategy is exempt from the HV_REGIME suspension.</summary>
    public bool TradesHighVolume(string strategy) =>
        _strategies.TryGetValue(strategy, out var impl) && impl.TradesHighVolume;

    public Task<decimal?> GetCurrentPriceAsync(BotOptions opts, CancellationToken ct)
        => _prices.GetPriceAsync(opts, ct);

    public async Task<EntryDecision> ShouldEnterAsync(
        string strategy,
        BotOptions opts,
        IReadOnlyList<BotTrade> openTrades,
        decimal currentPrice,
        CancellationToken ct)
    {
        if (!_strategies.TryGetValue(strategy, out var impl))
        {
            _log.LogWarning("[StrategyEvaluator] Unknown strategy '{Strategy}', skipping", strategy);
            return new EntryDecision(false);
        }

        var ctx      = new StrategyContext(opts, openTrades, currentPrice);
        var decision = await impl.EvaluateEntryAsync(ctx, ct);

        // Drop SHORT signals the venue cannot fill here, at Information level, rather than
        // letting the order engine refuse each one as an error.
        if (decision.Pass && decision.Side == "SHORT" && !_orderEngine.SupportsShort(opts))
        {
            _log.LogInformation(
                "[StrategyEvaluator] {Strategy} signalled SHORT but {Exchange} cannot short in this " +
                "mode (spot is long-only). Skipping the entry. [{Rationale}]",
                strategy, opts.Exchange, decision.Rationale ?? "no rationale");

            return new EntryDecision(false, Rationale: $"SHORT not executable on {opts.Exchange} spot");
        }

        return decision;
    }

    /// <param name="clockTrusted">
    /// False when the wall clock jumped between cycles. The timeout is skipped while false;
    /// price-based exits are unaffected. See <see cref="BotStateService.TouchEval"/>.
    /// </param>
    public async Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, bool clockTrusted = true,
        CancellationToken ct = default)
    {
        var held = DateTime.UtcNow - trade.OpenedAt;

        // Hold limit. A strategy's own limit wins. Otherwise keyed on the entry path:
        // news-print entries get HighVolumeMaxHoldMinutes (reversal legs
        // HighVolumeReversalMaxHoldMinutes) and close as HV_TIMEOUT; everything else gets
        // MaxHoldMinutes. A 0 on either news-print knob falls back to the next one.
        _strategies.TryGetValue(trade.Strategy, out var impl);

        var isWave  = EntryPaths.IsWaiver(trade.EntryPath);

        var isReversal = string.Equals(trade.EntryPath, EntryPaths.HighVolumeReversal, StringComparison.Ordinal);

        var waveHold = isReversal && opts.HighVolumeReversalMaxHoldMinutes > 0
            ? opts.HighVolumeReversalMaxHoldMinutes
            : opts.HighVolumeMaxHoldMinutes;

        var maxHold = impl?.MaxHoldMinutes is > 0 and var own
            ? own
            : isWave && waveHold > 0
                ? waveHold
                : opts.MaxHoldMinutes;

        // A negative hold means the clock or the row is wrong; neither is a reason to close.
        if (held < TimeSpan.Zero)
        {
            _log.LogError(
                "[Exit] Trade {Id} reports a negative hold time ({Held:F1} min): opened_at is " +
                "{Opened:O} but now is {Now:O}. Not applying the timeout — the clock or the row is " +
                "wrong, and neither is a reason to close a real position. Price-based exits still apply.",
                trade.Id, held.TotalMinutes, trade.OpenedAt, DateTime.UtcNow);
        }
        else if (held.TotalMinutes >= maxHold)
        {
            if (clockTrusted)
                return new ExitDecision(true, isWave ? "HV_TIMEOUT" : "TIMEOUT", currentPrice);

            _log.LogError(
                "[Exit] Trade {Id} would time out at {Held:F1} min against a {Max} min limit, but " +
                "the eval clock jumped this cycle so that figure is not trustworthy. Holding. If the " +
                "position really is this old it will time out next cycle, once the clock is sane.",
                trade.Id, held.TotalMinutes, maxHold);
        }

        // A position whose strategy is not registered has no stop or target evaluated, since
        // those live in the strategy. Reported once per name, at Error.
        if (impl is null)
        {
            if (_orphanedStrategiesReported.Add(trade.Strategy))
                _log.LogError(
                    "[Exit] Trade {Id} was opened by '{Strategy}', which is not registered in this " +
                    "build. Its stop ({Stop}) and target ({Target}) are NOT being evaluated — only " +
                    "the timeout still applies to it. Registered strategies are " +
                    "[{Known}]. Close it by hand, or restore the strategy.",
                    trade.Id, trade.Strategy, trade.StopPrice, trade.TargetPrice,
                    string.Join(", ", _strategies.Keys));

            return new ExitDecision(false, null, currentPrice);
        }

        return await impl.EvaluateExitAsync(trade, currentPrice, opts, ct);
    }
}

/// <param name="DynamicStopPrice">
/// The stop the dynamic widening is currently applying, or null. Carried so the caller can
/// persist it for an operator; it must never be fed back into the widening arithmetic.
/// </param>
/// <param name="DynamicTargetPrice">The target under the same rule, same caveats.</param>
public sealed record ExitDecision(
    bool     ShouldExit,
    string?  Reason,
    decimal  CurrentPrice,
    decimal? DynamicStopPrice   = null,
    decimal? DynamicTargetPrice = null);
