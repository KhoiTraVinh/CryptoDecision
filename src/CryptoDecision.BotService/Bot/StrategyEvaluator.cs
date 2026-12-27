using CryptoDecision.BotService.Strategies;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>Delegates to strategies by name, supplies the live price and applies hold-time exits.</summary>
public sealed class StrategyEvaluator
{
    private readonly IReadOnlyDictionary<string, ITradingStrategy> _strategies;
    private readonly PriceFeedResolver _prices;
    private readonly ILogger<StrategyEvaluator> _log;

    // Unregistered strategies with open positions, so each is reported once.
    private readonly HashSet<string> _orphanedStrategiesReported =
        new(StringComparer.OrdinalIgnoreCase);

    public StrategyEvaluator(
        IEnumerable<ITradingStrategy> strategies,
        PriceFeedResolver             prices,
        ILogger<StrategyEvaluator>    log)
    {
        // Duplicate names throw here, at startup.
        _strategies = strategies.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        _prices     = prices;
        _log        = log;

        _log.LogInformation("[StrategyEvaluator] Registered strategies: [{Names}]",
            string.Join(", ", _strategies.Keys));
    }

    /// <summary>The exit geometry a strategy will place, or null when unregistered or undeclared.</summary>
    public StrategyRiskProfile? DescribeRisk(string strategy) =>
        _strategies.TryGetValue(strategy, out var impl) ? impl.DescribeRisk() : null;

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

        return await impl.EvaluateEntryAsync(new StrategyContext(opts, currentPrice), ct);
    }

    /// <param name="clockTrusted">False after a wall-clock jump; the timeout is skipped, price exits are not.</param>
    public ExitDecision EvaluateExit(
        BotTrade trade, decimal currentPrice, BotOptions opts, bool clockTrusted)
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
                return new ExitDecision(true, isWave ? "HV_TIMEOUT" : "TIMEOUT");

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

            return new ExitDecision(false, null);
        }

        return impl.EvaluateExit(trade, currentPrice, opts);
    }
}

/// <summary>Whether to close a position, and why.</summary>
public sealed record ExitDecision(bool ShouldExit, string? Reason);
