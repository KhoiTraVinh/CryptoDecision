using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>How the bot places and closes orders; RoutingOrderEngine picks the engine per trade.</summary>
public interface IOrderEngine
{
    /// <param name="geometry">Required stop and target; the engine arms the exchange-side OCO from it.</param>
    Task<BotTrade> OpenPositionAsync(string symbol, string strategy, string side, decimal price, decimal capitalUsd, CancellationToken ct, StopGeometry? geometry = null, string? entryPath = null);
    Task<BotTrade> CloseTradeAsync(BotTrade trade, decimal exitPrice, string reason, CancellationToken ct);

    /// <summary>Null when this engine can trade the configuration; otherwise why not.</summary>
    string? DescribeRefusal(BotOptions opts);

    /// <summary>Whether a SHORT entry can actually be executed under this configuration.</summary>
    bool SupportsShort(BotOptions opts);

    /// <summary>Records a close the venue made on its own; returns the closed trade, or null if still open.</summary>
    Task<BotTrade?> ReconcileAsync(BotTrade trade, CancellationToken ct);
}

/// <summary>
/// Simulates fills at the real top of book with real per-leg fees and the live sizing.
/// An upper bound: every resting entry fills and stop slippage is not modelled.
/// </summary>
public sealed class PaperOrderEngine(
    BotRepository      repo,
    BotStateService    state,
    OkxOptions         okxOptions,
    OkxTradingClient   trading,
    OkxInstrumentCache instruments,
    ILogger<PaperOrderEngine> log) : IOrderEngine
{
    // Maker on the post-only entry, taker on the OCO exit, as live.
    private const decimal EntryFeeRate = TradingCosts.OkxMakerFeeRate;
    private const decimal ExitFeeRate  = TradingCosts.OkxTakerFeeRate;

    /// <summary>
    /// Simulated fill price from the real book: maker rests on its own side, taker crosses.
    /// Falls back to <paramref name="fallback"/>, with a warning, when the book is unreadable.
    /// </summary>
    private async Task<decimal> FillPriceAsync(
        string symbol, string side, bool maker, decimal fallback, CancellationToken ct)
    {
        try
        {
            var instrument = await instruments.GetSwapAsync(symbol, ct);
            var quote      = await trading.GetQuoteAsync(instrument.InstId, ct);

            if (quote?.Bid is not { } bid || quote.Ask is not { } ask || bid <= 0m || ask <= bid)
            {
                log.LogWarning(
                    "[PaperBot] No usable two-sided quote for {Symbol} (bid={Bid}, ask={Ask}); " +
                    "filling at {Price} instead. This row carries no spread cost and is not " +
                    "comparable with the others.",
                    symbol, quote?.BidRaw ?? "none", quote?.AskRaw ?? "none", fallback);
                return fallback;
            }

            var isBuy = side is "LONG" or "BUY";

            return maker
                ? (isBuy ? bid : ask)
                : (isBuy ? ask : bid);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(
                "[PaperBot] Could not read the book for {Symbol} ({Err}); filling at {Price}. " +
                "This row carries no spread cost.", symbol, ex.Message, fallback);
            return fallback;
        }
    }

    public string? DescribeRefusal(BotOptions opts) => null;

    public bool SupportsShort(BotOptions opts) => true;

    /// <summary>Nothing outside this process can close a simulated position.</summary>
    public Task<BotTrade?> ReconcileAsync(BotTrade trade, CancellationToken ct)
        => Task.FromResult<BotTrade?>(null);

    public async Task<BotTrade> OpenPositionAsync(
        string symbol, string strategy, string side, decimal price, decimal capitalUsd,
        CancellationToken ct,
        StopGeometry? geometry = null,
        string? entryPath = null)
    {
        // Same sizing and ceiling as live, so a paper run rehearses the live one.
        var sized = EntrySizing.Resolve(
            capitalUsd, state.Options.RiskPctPerTrade, okxOptions.MaxOrderNotionalUsd,
            geometry, state.Options.FixedNotionalUsd);

        var notional = sized.NotionalUsd;

        if (sized.CapBound)
            log.LogInformation(
                "[PaperBot] Sizing asked for {Asked} but the per-order ceiling is {Cap} — capping, " +
                "so this simulated fill matches what the live engine would have placed.",
                sized.AskedNotionalUsd, okxOptions.MaxOrderNotionalUsd);

        price = await FillPriceAsync(symbol, side, maker: true, price, ct);

        var qty = Math.Round(notional / price, 6);

        var filledNotional = Math.Round(qty * price, 4);
        var entryFee       = Math.Round(filledNotional * EntryFeeRate, 8);
        var trade = new BotTrade
        {
            Symbol      = symbol,
            Side        = side,
            Strategy    = strategy,
            EntryPrice  = price,
            Quantity    = qty,
            NotionalUsd = filledNotional,
            FeeUsd      = entryFee,
            Status      = "OPEN",
            OpenedAt    = DateTime.UtcNow,
            Mode        = "PAPER",
            EntryPath   = entryPath,
            Exchange    = state.Options.Exchange,
            Leverage    = okxOptions.Leverage,
            MarginMode  = okxOptions.MarginMode,

            StopPrice     = geometry?.RebaseTo(price, side).StopPrice,
            TargetPrice   = geometry?.RebaseTo(price, side).TargetPrice,
            AtrPctAtEntry = geometry is null ? null : (decimal)geometry.AtrPctUsed,
        };

        trade = trade with { Id = await repo.InsertTradeAsync(trade, ct) };

        log.LogInformation(
            "[PaperBot] OPEN {Side} {Symbol} @ ${Price} qty={Qty} notional=${Notional} fee=${Fee}",
            side, symbol, price, qty, filledNotional, entryFee);

        return trade;
    }

    /// <summary>Settles a simulated position net of both fee legs; funding is not modelled.</summary>
    public async Task<BotTrade> CloseTradeAsync(
        BotTrade trade, decimal exitPrice, string reason, CancellationToken ct)
    {
        // The exit crosses the spread on the closing order's side.
        var closingSide = trade.Side == "SHORT" ? "BUY" : "SELL";
        exitPrice = await FillPriceAsync(trade.Symbol, closingSide, maker: false, exitPrice, ct);

        var exitFee = Math.Round(trade.Quantity * exitPrice * ExitFeeRate, 8);

        var rawPnl = trade.Side == "SHORT"
            ? (trade.EntryPrice - exitPrice) * trade.Quantity
            : (exitPrice - trade.EntryPrice) * trade.Quantity;

        // FeeUsd already holds the entry leg.
        var totalFee = Math.Round((trade.FeeUsd ?? 0m) + exitFee, 8);
        var pnlUsd   = Math.Round(rawPnl - totalFee, 4);

        trade.FeeUsd = totalFee;
        var pnlPct = trade.NotionalUsd > 0m ? Math.Round(pnlUsd / trade.NotionalUsd, 6) : 0m;

        trade.ExitPrice   = exitPrice;
        trade.PnlUsd      = pnlUsd;
        trade.PnlPct      = pnlPct;
        trade.Status      = "CLOSED";
        trade.ClosedAt    = DateTime.UtcNow;
        trade.CloseReason = reason;

        await repo.CloseTradeAsync(trade, ct);

        log.LogInformation(
            "[PaperBot] CLOSE {Symbol} @ ${Exit} reason={Reason} PnL={Pnl:+0.0000;-0.0000} USD ({PnlPct:P2})",
            trade.Symbol, exitPrice, reason, pnlUsd, pnlPct);

        return trade;
    }
}
