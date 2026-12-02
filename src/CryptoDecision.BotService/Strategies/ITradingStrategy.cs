using CryptoDecision.BotService.Bot;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.Strategies;

/// <summary>A trading strategy. A new strategy is one class plus a DI registration.</summary>
public interface ITradingStrategy
{
    /// <summary>Strategy identifier matching BotOptions.ActiveStrategies values.</summary>
    string Name { get; }

    /// <summary>
    /// The rule this instance applies, in one sentence with its live thresholds. Logged at
    /// startup so the running rule is never inferred from config.
    /// </summary>
    string DescribeRule();

    /// <summary>
    /// The stop and target this strategy will place at their narrowest, or null when it uses
    /// the configured percentages. The startup risk gate judges this, not bot_config's
    /// fallback take_profit_pct/stop_loss_pct.
    /// </summary>
    StrategyRiskProfile? DescribeRisk(BotOptions opts);

    /// <summary>Evaluate whether to open a new position.</summary>
    Task<EntryDecision> EvaluateEntryAsync(StrategyContext ctx, CancellationToken ct);

    /// <summary>
    /// Evaluate whether to close an existing position. Asynchronous because an exit may read
    /// live market data.
    /// </summary>
    Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, CancellationToken ct);
}

/// <summary>Immutable context passed to strategy entry evaluation.</summary>
public sealed record StrategyContext(
    BotOptions               Options,
    IReadOnlyList<BotTrade>  OpenTrades,
    decimal                  CurrentPrice
);
