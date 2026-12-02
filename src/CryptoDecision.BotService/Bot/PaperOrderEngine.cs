using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>
/// How the bot places and closes orders. Implemented by <see cref="PaperOrderEngine"/> for
/// simulation and OkxOrderEngine for live trading; RoutingOrderEngine picks per trade.
/// </summary>
public interface IOrderEngine
{
    /// <param name="geometry">
    /// Stop and target for this entry, or null for the configured percentages. Passed into
    /// the engine because the exchange-side OCO is armed inside OpenPositionAsync and must
    /// guard the same levels the bot watches.
    /// </param>
    Task<BotTrade> OpenPositionAsync(string symbol, string strategy, string side, decimal price, decimal capitalUsd, decimal positionPct, CancellationToken ct, StopGeometry? geometry = null, string? entryPath = null);
    Task<BotTrade> CloseTradeAsync(BotTrade trade, decimal exitPrice, string reason, CancellationToken ct);

    /// <summary>
    /// Null when this engine can trade the configuration; otherwise why not, phrased for an
    /// operator. Lets the bot refuse to start rather than, say, paper-trade while bot_config
    /// says live.
    /// </summary>
    string? DescribeRefusal(BotOptions opts);

    /// <summary>Whether a SHORT entry can actually be executed under this configuration.</summary>
    bool SupportsShort(BotOptions opts);

    /// <summary>
    /// Checks whether the venue already closed this position on its own and, if so, records
    /// the close from the exchange's fill. Returns the closed trade, or null if still open.
    /// </summary>
    Task<BotTrade?> ReconcileAsync(BotTrade trade, CancellationToken ct);
}

/// <summary>
/// Paper trading engine: simulates fills without placing any order.
///
/// Fills use the real top of book and the real per-leg fees (entry rests like the live
/// post-only order, exit crosses like the live OCO). Sizing, the ceiling, the geometry,
/// leverage and margin mode come from the same places the live engine reads.
///
/// Still an upper bound: every resting entry is assumed to fill, and slippage past the
/// stop is not modelled.
/// </summary>
public sealed class PaperOrderEngine(
    BotRepository      repo,
    IFeatureRepository featureRepo,
    BotStateService    state,
    CryptoDecision.BotService.Exchanges.OkxOptions okxOptions,
    // Read-only, for the real top of book. See FillPriceAsync.
    CryptoDecision.BotService.Exchanges.OkxTradingClient trading,
    CryptoDecision.BotService.Exchanges.OkxInstrumentCache instruments,
    ILogger<PaperOrderEngine> log) : IOrderEngine
{
    // Per leg, as live: maker on the post-only entry, taker on the OCO exit.
    private const decimal EntryFeeRate = TradingCosts.OkxMakerFeeRate;
    private const decimal ExitFeeRate  = TradingCosts.OkxTakerFeeRate;

    /// <summary>
    /// Where a simulated order fills, from the real top of book. <paramref name="maker"/>
    /// true models the resting entry (a buy on the bid, a sell on the ask); false models the
    /// exit crossing (a sell hits the bid, a buy lifts the ask).
    ///
    /// Falls back to the passed price, with a warning, when the book cannot be read — a
    /// simulation must never block on the network, but the fallback must not be silent.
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

    /// <summary>Simulation can honour any configuration, so it never refuses.</summary>
    public string? DescribeRefusal(BotOptions opts) => null;

    /// <summary>Simulation can always short.</summary>
    public bool SupportsShort(BotOptions opts) => true;

    /// <summary>Nothing outside this process can close a simulated position.</summary>
    public Task<BotTrade?> ReconcileAsync(BotTrade trade, CancellationToken ct)
        => Task.FromResult<BotTrade?>(null);

    public async Task<BotTrade> OpenPositionAsync(
        string symbol, string strategy, string side, decimal price, decimal capitalUsd,
        decimal positionPct, CancellationToken ct,
        StopGeometry? geometry = null,
        string? entryPath = null)
    {
        // Same sizing call as the live engine, including the per-order ceiling, so a paper
        // run rehearses the live one.
        var sized = await EntrySizing.ResolveAsync(
            featureRepo, symbol, capitalUsd, positionPct, state.Options.RiskPctPerTrade,
            okxOptions.MaxOrderNotionalUsd, geometry, state.Options.FixedNotionalUsd, ct);

        var size     = sized.Size;
        var notional = sized.NotionalUsd;

        if (sized.CapBound)
            log.LogInformation(
                "[PaperBot] Sizing asked for {Asked} but the per-order ceiling is {Cap} — capping, " +
                "so this simulated fill matches what the live engine would have placed.",
                sized.AskedNotionalUsd, okxOptions.MaxOrderNotionalUsd);

        // The entry rests, so it fills on its own side of the book.
        price = await FillPriceAsync(symbol, side, maker: true, price, ct);

        var qty = Math.Round(notional / price, 6);

        // Notional is the position's value; the fee is a separate cost, as in the live engine.
        var filledNotional = Math.Round(qty * price, 4);
        var entryFee       = Math.Round(filledNotional * EntryFeeRate, 8);
        // Only fires on the fallback sizing path; risk-based sizing reports 1.0.
        if (size.VolatilityScalar < 1.0)
            log.LogInformation(
                "[PaperBot] Vol-adjusted size: scalar={Scalar:P0} notional={Notional}",
                size.VolatilityScalar, notional);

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
            // The venue whose prices drove this simulated fill.
            Exchange    = state.Options.Exchange,
            Leverage    = okxOptions.Leverage,
            MarginMode  = okxOptions.MarginMode,

            // Same levels the live engine would arm, so paper exits where live would.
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

    /// <summary>
    /// Settles a simulated position, charging both legs: gross P&amp;L less the entry and exit
    /// fees, the same shape as OkxOrderEngine.ApplyExit. Funding is not modelled.
    /// </summary>
    public async Task<BotTrade> CloseTradeAsync(
        BotTrade trade, decimal exitPrice, string reason, CancellationToken ct)
    {
        // The exit crosses the spread. The side is the CLOSING order's: closing a LONG is a
        // sell that hits the bid, closing a SHORT is a buy that lifts the ask.
        var closingSide = trade.Side == "SHORT" ? "BUY" : "SELL";
        exitPrice = await FillPriceAsync(trade.Symbol, closingSide, maker: false, exitPrice, ct);

        // Charged on the value being closed, as the exchange bills it.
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
