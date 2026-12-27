using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>How the bot places and closes orders; RoutingOrderEngine picks the engine per trade.</summary>
public interface IOrderEngine
{
    /// <param name="geometry">Required stop and target; the engine arms the exchange-side OCO from it.</param>
    Task<BotTrade> OpenPositionAsync(
        string symbol, string strategy, string side, decimal price, decimal capitalUsd,
        StopGeometry? geometry, string? entryPath, CancellationToken ct);

    Task<BotTrade> CloseTradeAsync(BotTrade trade, decimal exitPrice, string reason, CancellationToken ct);

    /// <summary>Null when this engine can trade the configuration; otherwise why not.</summary>
    string? DescribeRefusal(BotOptions opts);

    /// <summary>Records a close the venue made on its own; returns the closed trade, or null if still open.</summary>
    Task<BotTrade?> ReconcileAsync(BotTrade trade, CancellationToken ct);
}
