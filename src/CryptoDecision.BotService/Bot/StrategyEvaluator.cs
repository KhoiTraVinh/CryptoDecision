using CryptoDecision.BotService.Strategies;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>Delegates to strategies by name, supplies the live price and applies hold-time exits.</summary>
public sealed class StrategyEvaluator
{
    private readonly IReadOnlyDictionary<string, ITradingStrategy> _strategies;
    private readonly PriceFeedResolver _prices;
    private readonly IOrderEngine _orderEngine;
    private readonly ILogger<StrategyEvaluator> _log;

    // Unregistered strategies with open positions, so each is reported once.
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

    /// <summary>The exit geometry a strategy will place, or null when unregistered or undeclared.</summary>
    public StrategyRiskProfile? DescribeRisk(string strategy, BotOptions opts) =>
        _strategies.TryGetValue(strategy, out var impl) ? impl.DescribeRisk(opts) : null;

    public Task<decimal?> GetCurrentPriceAsync(BotOptions opts, CancellationToken ct)
        => _prices.GetPriceAsync(opts, ct);

    public async Task<EntryDecision> ShouldEnterAsync(
        string strategy,
        BotOptions opts,
        decimal currentPrice,
        CancellationToken ct)
    {
        if (!_strategies.TryGetValue(strategy, out var impl))
        {
            _log.LogWarning("[StrategyEvaluator] Unknown strategy '{Strategy}', skipping", strategy);
            return new EntryDecision(false);
        }

        var ctx      = new StrategyContext(opts, currentPrice);
        var decision = await impl.EvaluateEntryAsync(ctx, ct);

        // Drop unfillable SHORTs here rather than have the engine refuse each as an error.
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

    /// <param name="clockTrusted">False after a wall-clock jump; the timeout is skipped, price exits are not.</param>
    public async Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, bool clockTrusted = true,
        CancellationToken ct = default)
    {
        var held = DateTime.UtcNow - trade.OpenedAt;

        // Hold limit by entry path; a 0 on an HV knob falls back to the next one.
        _strategies.TryGetValue(trade.Strategy, out var impl);

        var isWave     = EntryPaths.IsHighVolume(trade.EntryPath);
        var isReversal = string.Equals(trade.EntryPath, EntryPaths.HighVolumeReversal, StringComparison.Ordinal);

        var waveHold = isReversal && opts.HighVolumeReversalMaxHoldMinutes > 0
            ? opts.HighVolumeReversalMaxHoldMinutes
            : opts.HighVolumeMaxHoldMinutes;

        var maxHold = isWave && waveHold > 0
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

        // Stop and target live in the strategy, so an unregistered one leaves only the timeout.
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

/// <summary>Whether to close a position, why, and at what price.</summary>
public sealed record ExitDecision(bool ShouldExit, string? Reason, decimal CurrentPrice);
