using CryptoDecision.BotService.Bot;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.Strategies;

/// <summary>A trading strategy. A new strategy is one class plus a DI registration.</summary>
public interface ITradingStrategy
{
    /// <summary>Strategy identifier matching BotOptions.ActiveStrategies values.</summary>
    string Name { get; }

    /// <summary>The live rule in one sentence, logged at startup.</summary>
    string DescribeRule();

    /// <summary>Narrowest stop and target placed, or null to use the configured percentages.</summary>
    StrategyRiskProfile? DescribeRisk(BotOptions opts);

    /// <summary>Evaluate whether to open a new position.</summary>
    Task<EntryDecision> EvaluateEntryAsync(StrategyContext ctx, CancellationToken ct);

    /// <summary>Evaluate whether to close an existing position.</summary>
    Task<ExitDecision> EvaluateExitAsync(
        BotTrade trade, decimal currentPrice, BotOptions opts, CancellationToken ct);
}

/// <summary>Immutable context passed to strategy entry evaluation.</summary>
public sealed record StrategyContext(
    BotOptions               Options,
    decimal                  CurrentPrice
);
