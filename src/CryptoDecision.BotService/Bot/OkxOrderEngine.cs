using CryptoDecision.BotService.Exchanges;
using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>
/// A post-only entry rested its full window without being crossed. The expected cost of
/// maker entries, so the caller logs it as a Warning. Not thrown when the exchange cancels
/// a post-only order right after accepting it — that is a pricing defect and stays an error.
/// </summary>
public sealed class MakerEntryNotFilledException(string message)
    : InvalidOperationException(message);

/// <summary>
/// Places real orders on OKX USDT-margined perpetual swaps.
///
/// Leverage brings liquidation, so this engine keeps the stop loss the thing that closes a
/// losing trade: leverage is set per instrument before the first order,
/// <see cref="DescribeRefusal"/> rejects a stop too close to liquidation, and every entry
/// arms a reduce-only OCO at the exchange before returning.
///
/// The trade row is built from the actual fill, every refusal happens before placement,
/// and <see cref="BotTrade.Quantity"/> is in base units (contracts are derived at order time).
/// </summary>
public sealed class OkxOrderEngine(
    OkxTradingClient   trading,
    OkxInstrumentCache instruments,
    OkxOptions         okxOptions,
    IOkxCredentialSource credentials,
    BotRepository      repo,
    IFeatureRepository featureRepo,
    BotStateService    state,
    ILogger<OkxOrderEngine> log) : IOrderEngine
{
    public const string ExchangeName = "OKX";

    /// <summary>
    /// How much of the distance to liquidation the stop loss may occupy. At 0.5 the stop
    /// fires no later than halfway there, leaving room for funding and fee drag.
    /// </summary>
    private const decimal MaxStopShareOfLiquidation = 0.5m;

    public string? DescribeRefusal(BotOptions opts)
    {
        var configRefusal = okxOptions.DescribeRefusal();
        if (configRefusal is not null) return configRefusal;

        // Asked of the credential source, since the key may be the app-linked one. With
        // nothing linked this must be a refusal, not an exception at signing time.
        var credentialRefusal = credentials.DescribeRefusal();
        if (credentialRefusal is not null) return credentialRefusal;

        // A read-only key authenticates and reads fine and is refused only when an order is
        // submitted, so check the permission up front. Null = not read yet, not a refusal.
        if (trading.CanTrade == false)
            return "this OKX API key is read-only. Enable the Trade permission on it in the OKX API " +
                   "settings, or create a key that has it — a read-only key authenticates fine and " +
                   "is refused only at the moment an order is placed (code 50123).";

        // With the stop too far out for the leverage, the exchange liquidates first — a
        // worse price plus a liquidation fee.
        var liquidationDistance = okxOptions.ApproxLiquidationDistance;
        var maxStop             = liquidationDistance * MaxStopShareOfLiquidation;

        if (opts.StopLossPct > maxStop)
            return $"a {opts.StopLossPct:P2} stop loss at {okxOptions.Leverage}x leverage sits past " +
                   $"{MaxStopShareOfLiquidation:P0} of the ~{liquidationDistance:P1} distance to " +
                   $"liquidation. Lower the leverage below " +
                   $"{decimal.Floor(MaxStopShareOfLiquidation / Math.Max(opts.StopLossPct, 0.0001m))}x " +
                   $"— well below, not to it, since that figure puts the stop exactly on the " +
                   $"boundary this margin exists to keep clear of — or tighten the stop under " +
                   $"{maxStop:P2}.";

        return null;
    }

    /// <summary>Perpetuals can be shorted.</summary>
    public bool SupportsShort(BotOptions opts) => true;

    // ── Entry ─────────────────────────────────────────────────────────────────

    public async Task<BotTrade> OpenPositionAsync(
        string symbol, string strategy, string side, decimal price, decimal capitalUsd,
        decimal positionPct, CancellationToken ct,
        StopGeometry? geometry = null,
        string? entryPath = null)
    {
        var refusal = DescribeRefusal(state.Options);
        if (refusal is not null)
            throw new InvalidOperationException($"OKX live order refused: {refusal}");

        var positionSide = side switch
        {
            "LONG" or "BUY"   => "long",
            "SHORT" or "SELL" => "short",
            _ => throw new InvalidOperationException(
                     $"Unknown side '{side}'; expected LONG or SHORT."),
        };

        var instrument = await instruments.GetSwapAsync(symbol, ct);
        var config     = await trading.GetAccountConfigAsync(ct);

        await trading.EnsureLeverageAsync(instrument.InstId, ct);

        // Sizing is notional-based, as in paper mode: leverage only reduces the margin, so a
        // leverage change can never silently multiply exposure. Shared with the paper engine.
        var sizingOpts = state.Options;

        var sized = await EntrySizing.ResolveAsync(
            featureRepo, symbol, capitalUsd, positionPct, sizingOpts.RiskPctPerTrade,
            okxOptions.MaxOrderNotionalUsd, geometry, sizingOpts.FixedNotionalUsd, ct);

        var size     = sized.Size;
        var notional = sized.NotionalUsd;

        if (sizingOpts.FixedNotionalUsd > 0m)
            log.LogInformation(
                "[OKX] Size set in the app: {Amount} per trade over a {Stop:P2} stop = " +
                "{Notional} notional, {RiskUsd:F2} USD at risk.",
                sizingOpts.FixedNotionalUsd, geometry!.StopPct, notional,
                notional * geometry.StopPct);
        else if (sized.RiskBased)
            log.LogInformation(
                "[OKX] Risk-based size: {Risk:P2} of {Capital} capital over a {Stop:P2} stop = " +
                "{Notional} notional, {RiskUsd:F2} USD at risk.",
                sizingOpts.RiskPctPerTrade, capitalUsd, geometry!.StopPct, sized.AskedNotionalUsd,
                capitalUsd * sizingOpts.RiskPctPerTrade);
        else if (size.VolatilityScalar < 1.0)
            log.LogInformation(
                "[OKX] Vol-adjusted size: vol={Vol:F1}% scalar={Scalar:P0} notional={Notional} " +
                "(from {Pct:P0} of {Capital})",
                sized.VolatilityPct, size.VolatilityScalar, sized.AskedNotionalUsd,
                positionPct, capitalUsd);
        if (sized.CapBound)
        {
            // Restate the risk after the cap: while it binds, risk_pct_per_trade no longer
            // describes anything and the real risk is the ceiling times the stop.
            var stopPct    = geometry is { StopPct: > 0m } g ? g.StopPct : 0m;
            var askedRisk  = sized.AskedNotionalUsd * stopPct;
            var cappedRisk = notional * stopPct;

            log.LogWarning(
                "[OKX] Sizing asked for ${Asked} but the per-order ceiling is ${Cap} — capping. " +
                "Real risk on this trade is ${CappedRisk:F3}, not the ${AskedRisk:F3} the risk " +
                "model asked for. While the ceiling binds, risk_pct_per_trade has no effect and " +
                "every order is ${Cap}. Raise Okx__MaxOrderNotionalUsd to make the risk setting " +
                "mean what it says, or lower capital_usd so the two agree.",
                sized.AskedNotionalUsd, okxOptions.MaxOrderNotionalUsd, cappedRisk, askedRisk,
                okxOptions.MaxOrderNotionalUsd);
        }

        if (notional < okxOptions.MinOrderNotionalUsd)
            throw new InvalidOperationException(
                $"Order notional ${notional} is below the ${okxOptions.MinOrderNotionalUsd} minimum. " +
                "Raise capital_usd or position_pct, or the exchange will reject the order as dust.");

        // notional → base units → contracts, floored onto the contract grid.
        var targetBase = notional / price;
        var contracts  = OkxSizing.FloorToStep(targetBase / instrument.ContractValue, instrument.LotSize);

        if (contracts < instrument.MinSize)
            throw new InvalidOperationException(
                $"${notional} at {price} is {contracts} contracts of {instrument.InstId} " +
                $"({instrument.ContractValue} {instrument.BaseCcy} each), under OKX's " +
                $"{instrument.MinSize} minimum. Raise the position size.");

        // Re-check the minimum against what will actually be sent: flooring only shrinks.
        var actualNotional = contracts * instrument.ContractValue * price;

        // If only the lot grid pushed a valid request under the minimum, step up one lot
        // rather than refuse — but never past the per-order ceiling.
        if (actualNotional < okxOptions.MinOrderNotionalUsd
            && notional >= okxOptions.MinOrderNotionalUsd)
        {
            var steppedContracts = contracts + instrument.LotSize;
            var steppedNotional  = steppedContracts * instrument.ContractValue * price;

            if (steppedNotional <= okxOptions.MaxOrderNotionalUsd)
            {
                log.LogInformation(
                    "[OKX] ${Asked} floors to {Floored} contracts (${FlooredNotional:F2}), under the " +
                    "${Min} minimum — stepping up one {Lot} lot to {Stepped} contracts " +
                    "(${SteppedNotional:F2}).",
                    notional, contracts, actualNotional, okxOptions.MinOrderNotionalUsd,
                    instrument.LotSize, steppedContracts, steppedNotional);

                contracts      = steppedContracts;
                actualNotional = steppedNotional;
            }
        }

        if (actualNotional < okxOptions.MinOrderNotionalUsd)
            throw new InvalidOperationException(
                $"After flooring to the {instrument.LotSize} lot grid the order is ${actualNotional:F2}, " +
                $"below the ${okxOptions.MinOrderNotionalUsd} minimum, and one lot up would breach the " +
                $"${okxOptions.MaxOrderNotionalUsd} per-order ceiling. Raise capital_usd or position_pct.");

        // Margin is checked against the order actually being sent.
        var marginNeeded = actualNotional / okxOptions.Leverage;
        var available    = await trading.GetAvailableAsync(instrument.QuoteCcy, ct);

        if (available < marginNeeded * 1.05m)
            throw new InvalidOperationException(
                $"OKX {instrument.QuoteCcy} available balance is {available:F2}, short of the " +
                $"{marginNeeded:F2} margin this ${actualNotional:F2} position needs at " +
                $"{okxOptions.Leverage}x. Fund the account or lower the position size.");

        var entrySide  = positionSide == "long" ? "buy" : "sell";
        var payloadPos = config.IsHedgeMode ? positionSide : null;

        var (orderId, fill) = await AcquireEntryFillAsync(
            instrument, entrySide, payloadPos, contracts, price, ct);

        // A linear perp charges its fee in the quote currency, so the filled size arrives intact.
        var filledBase   = fill.FilledContracts * instrument.ContractValue;
        var entryFeeUsd  = fill.FeeAbs;
        var filledNotion = filledBase * fill.AveragePrice;

        var trade = new BotTrade
        {
            Symbol       = symbol,
            Side         = positionSide == "long" ? "LONG" : "SHORT",
            Strategy     = strategy,
            EntryPrice   = fill.AveragePrice,
            Quantity     = filledBase,
            NotionalUsd  = Math.Round(filledNotion, 4),
            Status       = "OPEN",
            OpenedAt     = DateTime.UtcNow,
            Mode         = "LIVE",
            EntryPath    = entryPath,
            Exchange     = ExchangeName,
            EntryOrderId = orderId,
            FeeUsd       = Math.Round(entryFeeUsd, 8),
            Leverage     = okxOptions.Leverage,
            MarginMode   = okxOptions.MarginMode,

            // Set in memory too, so this cycle already manages the right levels.
            StopPrice     = geometry?.RebaseTo(fill.AveragePrice, side).StopPrice,
            TargetPrice   = geometry?.RebaseTo(fill.AveragePrice, side).TargetPrice,
            AtrPctAtEntry = geometry is null ? null : (decimal)geometry.AtrPctUsed,
        };

        try
        {
            trade = trade with { Id = await repo.InsertTradeAsync(trade, ct) };
        }
        catch (Exception ex)
        {
            // The position is already open; log everything needed to recreate the row.
            log.LogCritical(ex,
                "[OKX] FILLED BUT NOT RECORDED — order {OrdId} opened {Side} {Contracts} contracts " +
                "({Base} {BaseCcy}) on {InstId} at {Price}, and the bot_trades insert failed. This " +
                "position is open on the exchange and unmanaged. Record it manually before " +
                "restarting the bot.",
                orderId, positionSide, fill.FilledContracts, filledBase, instrument.BaseCcy,
                instrument.InstId, fill.AveragePrice);
            throw;
        }

        log.LogInformation(
            "[OKX] OPEN {Side} {Symbol} id={Id} {Contracts} contracts ({Base} {BaseCcy}) @ ${Price} " +
            "notional=${Notional} margin=${Margin} at {Lever}x fee=${Fee} " +
            "(signal ${Signal}, slippage {Slip:+0.000;-0.000}%)",
            trade.Side, symbol, trade.Id, fill.FilledContracts, filledBase, instrument.BaseCcy,
            fill.AveragePrice, trade.NotionalUsd, Math.Round(filledNotion / okxOptions.Leverage, 2),
            okxOptions.Leverage, trade.FeeUsd, price,
            price > 0m ? (fill.AveragePrice - price) / price * 100m : 0m);

        await ArmProtectiveExitAsync(trade, instrument, positionSide, fill.FilledContracts, geometry, ct);

        return trade;
    }

    /// <summary>
    /// Gets an entry fill: resting on the book when maker entries are on, crossing the spread
    /// otherwise. Throws when no position was opened; the caller treats that as a refused entry.
    /// </summary>
    private async Task<(string OrderId, OkxFill Fill)> AcquireEntryFillAsync(
        OkxInstrument instrument, string entrySide, string? payloadPos,
        decimal contracts, decimal signalPrice, CancellationToken ct)
    {
        if (!okxOptions.UseMakerEntries)
        {
            var takerId = await trading.PlaceSwapMarketOrderAsync(
                instrument.InstId, entrySide, payloadPos, contracts, reduceOnly: false, ct);

            return (takerId, await trading.WaitForFillAsync(instrument.InstId, takerId, ct));
        }

        var quote = await trading.GetQuoteAsync(instrument.InstId, ct);

        if (quote is null || !quote.HasTwoSidedQuote)
            throw new InvalidOperationException(
                $"OKX returned no usable two-sided quote for {instrument.InstId} " +
                $"(bid={quote?.BidRaw ?? "none"}, ask={quote?.AskRaw ?? "none"}). A maker order needs " +
                "a side to rest on; not entering this cycle.");

        var isBuy = entrySide == "buy";

        // Passive side: buy at the bid, sell at the ask. The offset steps away from the touch,
        // never across it, since a crossing post-only order is refused.
        var offset = instrument.TickSize * okxOptions.MakerPriceOffsetTicks;

        var limitPrice = isBuy
            ? quote.Bid!.Value - offset
            : quote.Ask!.Value + offset;

        limitPrice = OkxSizing.FloorToStep(limitPrice, instrument.TickSize);

        if (limitPrice <= 0m)
            throw new InvalidOperationException(
                $"Computed a non-positive limit price ({limitPrice}) for {instrument.InstId} from " +
                $"bid {quote.Bid} / ask {quote.Ask}. Not entering.");

        var placement = await trading.PlaceSwapPostOnlyOrderAsync(
            instrument.InstId, entrySide, payloadPos, contracts, limitPrice,
            reduceOnly: false, ct);

        if (!placement.Placed)
            throw new InvalidOperationException(
                $"Post-only {entrySide} on {instrument.InstId} at {limitPrice} was not accepted " +
                $"({placement.RejectCode}: {placement.RejectMessage ?? "no message"}). Usually the " +
                "book moved and the order would have crossed. Nothing is resting.");

        var orderId = placement.OrdId!;

        var restedFrom = DateTime.UtcNow;

        var fill = await trading.WaitForRestingFillAsync(
            instrument.InstId, orderId,
            okxOptions.MakerFillPollAttempts, okxOptions.MakerFillPollDelayMs, ct);

        if (fill is null)
        {
            // Two causes reach here and need different fixes: the window genuinely ran out
            // (re-decide next cycle), or OKX cancelled the post-only order almost at once
            // because it would have crossed (the limit was on the wrong side of the book).
            var waited  = DateTime.UtcNow - restedFrom;
            var budget  = TimeSpan.FromMilliseconds(
                (double)okxOptions.MakerFillPollAttempts * okxOptions.MakerFillPollDelayMs);

            // Ending in under one poll interval means the exchange ended it.
            var instant = waited < TimeSpan.FromMilliseconds(
                Math.Max(50, okxOptions.MakerFillPollDelayMs));

            if (!instant)
                throw new MakerEntryNotFilledException(
                    $"Post-only {entrySide} on {instrument.InstId} rested at {limitPrice} for " +
                    $"{waited.TotalSeconds:F0}s of a {budget.TotalSeconds:F0}s window without " +
                    "filling and was cancelled. No position was opened. This is the expected " +
                    "cost of maker entries — the next cycle will re-decide.");

            throw new InvalidOperationException(instant
                ? $"Post-only {entrySide} on {instrument.InstId} at {limitPrice} was accepted and " +
                  $"then CANCELLED BY THE EXCHANGE after {waited.TotalMilliseconds:F0}ms — it did " +
                  "not rest and did not time out. A post-only order is killed when it would have " +
                  "crossed, so the limit was on the wrong side of the book by the time OKX saw it. " +
                  "No position was opened. This is a pricing problem, not the cost of maker entries."
                : $"Post-only {entrySide} on {instrument.InstId} rested at {limitPrice} for " +
                  $"{waited.TotalSeconds:F0}s of a {budget.TotalSeconds:F0}s window without filling " +
                  "and was cancelled. No position was opened. This is the expected cost of maker " +
                  "entries — the next cycle will re-decide.");
        }

        // A partial fill under the minimum is closed out rather than kept unmanaged.
        var filledNotional = fill.FilledContracts * instrument.ContractValue * fill.AveragePrice;

        if (!fill.FullyFilled && filledNotional < okxOptions.MinOrderNotionalUsd)
        {
            log.LogWarning(
                "[OKX] Post-only {Side} on {InstId} filled only {Filled} contract(s) " +
                "(${Notional:F2}), under the ${Min} minimum. Closing the remainder immediately " +
                "rather than keeping a position too small to manage.",
                entrySide, instrument.InstId, fill.FilledContracts, filledNotional,
                okxOptions.MinOrderNotionalUsd);

            await UnwindDustAsync(instrument, entrySide, payloadPos, fill.FilledContracts, ct);

            throw new InvalidOperationException(
                $"Post-only {entrySide} on {instrument.InstId} filled ${filledNotional:F2}, under " +
                $"the ${okxOptions.MinOrderNotionalUsd} minimum; the fill has been closed out. " +
                "No position is open.");
        }

        if (!fill.FullyFilled)
            log.LogWarning(
                "[OKX] Post-only {Side} on {InstId} filled {Filled} contract(s) (${Notional:F2}) of " +
                "the {Requested} requested. Keeping the partial position — it clears the minimum — " +
                "and the stop will be armed against what actually filled.",
                entrySide, instrument.InstId, fill.FilledContracts, filledNotional, contracts);

        var slippageBps = signalPrice > 0m
            ? (double)((fill.AveragePrice - signalPrice) / signalPrice) * 10_000.0
            : 0.0;

        log.LogInformation(
            "[OKX] Maker entry filled: {Side} {InstId} at {Fill} (rested at {Limit}, signal was " +
            "{Signal}, {Slip:+0.0;-0.0} bps) fee=${Fee} — taker would have cost roughly " +
            "3 bps more on this leg.",
            entrySide, instrument.InstId, fill.AveragePrice, limitPrice, signalPrice,
            slippageBps, fill.FeeAbs);

        return (orderId, fill);
    }

    /// <summary>
    /// Closes a fill too small to keep with a reduce-only market order. Never throws, so the
    /// caller's refusal reason is not replaced; a failure is critical because it leaves a real
    /// unmanaged position.
    /// </summary>
    private async Task UnwindDustAsync(
        OkxInstrument instrument, string entrySide, string? payloadPos,
        decimal contracts, CancellationToken ct)
    {
        try
        {
            var closeSide = entrySide == "buy" ? "sell" : "buy";

            var closeId = await trading.PlaceSwapMarketOrderAsync(
                instrument.InstId, closeSide, payloadPos, contracts, reduceOnly: true, ct);

            await trading.WaitForFillAsync(instrument.InstId, closeId, ct);

            log.LogInformation(
                "[OKX] Closed the {Contracts}-contract partial fill on {InstId} via order {OrdId}.",
                contracts, instrument.InstId, closeId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogCritical(ex,
                "[OKX] Could not close a {Contracts}-contract partial fill on {InstId}. There is a " +
                "real position open that the bot has no row for, and therefore no stop loss. Close " +
                "it manually.", contracts, instrument.InstId);
        }
    }

    // ── Exchange-side protection ──────────────────────────────────────────────

    /// <summary>
    /// Rebuilds the geometry from levels stored on a trade, for re-arming an OCO. Reproduces
    /// the entry decision rather than re-measuring the market. Null when the trade has no
    /// usable stored levels, which falls back to the configured percentages.
    /// </summary>
    private static StopGeometry? GeometryFromTrade(BotTrade trade)
    {
        if (!trade.HasGeometry || trade.EntryPrice <= 0m) return null;

        var isLong = trade.Side != "SHORT";
        var entry  = trade.EntryPrice;

        var stopPct = isLong
            ? (entry - trade.StopPrice!.Value) / entry
            : (trade.StopPrice!.Value - entry) / entry;

        var targetPct = isLong
            ? (trade.TargetPrice!.Value - entry) / entry
            : (entry - trade.TargetPrice!.Value) / entry;

        // Levels that don't straddle the entry are corrupt; re-arming would put the stop on
        // the wrong side.
        if (stopPct <= 0m || targetPct <= 0m) return null;

        return new StopGeometry(
            StopPct:     stopPct,
            TargetPct:   targetPct,
            StopPrice:   trade.StopPrice.Value,
            TargetPrice: trade.TargetPrice.Value,
            AtrPctUsed:  (double)(trade.AtrPctAtEntry ?? 0m),
            RewardRisk:  stopPct > 0m ? targetPct / stopPct : 0m,
            Basis:       "restored from the stored levels");
    }

    /// <summary>
    /// Places the reduce-only OCO guarding an open position and persists its id. Never
    /// throws: the position exists either way and the bot still watches it, so a failure is
    /// logged as critical instead of unwinding a real fill.
    /// </summary>
    private async Task ArmProtectiveExitAsync(
        BotTrade trade, OkxInstrument instrument, string positionSide, decimal contracts,
        StopGeometry? geometry, CancellationToken ct)
    {
        var opts    = state.Options;
        var isLong  = positionSide == "long";
        var entry   = trade.EntryPrice;

        // The OCO is the stop that fires when the bot is down, so it must guard the
        // strategy's own levels (rebased onto the fill), not bot_config's percentages.
        var levels = geometry?.RebaseTo(entry, trade.Side);

        var takeProfitPct = levels?.TargetPct ?? opts.TakeProfitPct;
        var stopLossPct   = levels?.StopPct   ?? opts.StopLossPct;

        // Rounding always goes the direction that does not widen risk.
        var takeProfit = isLong
            ? OkxSizing.FloorToStep(entry * (1m + takeProfitPct), instrument.TickSize)
            : OkxSizing.CeilToStep (entry * (1m - takeProfitPct), instrument.TickSize);

        var stopLoss = isLong
            ? OkxSizing.CeilToStep (entry * (1m - stopLossPct), instrument.TickSize)
            : OkxSizing.FloorToStep(entry * (1m + stopLossPct), instrument.TickSize);

        var straddlesEntry = isLong
            ? takeProfit > entry && stopLoss < entry && stopLoss > 0m
            : takeProfit < entry && stopLoss > entry && takeProfit > 0m;

        if (!straddlesEntry)
        {
            log.LogCritical(
                "[OKX] Trade {Id} has no exchange-side stop: {Side} TP {Tp} / SL {Sl} do not straddle " +
                "the {Entry} entry price (tp={TpPct:P2}, sl={SlPct:P2}). " +
                "This leveraged position is protected only while the bot process is alive.",
                trade.Id, trade.Side, takeProfit, stopLoss, entry, takeProfitPct, stopLossPct);
            return;
        }

        try
        {
            var algoId = await trading.PlaceOcoExitAsync(
                instrument.InstId, positionSide, contracts, takeProfit, stopLoss, ct);

            trade.ExitAlgoId = algoId;
            await repo.UpdateExitAlgoIdAsync(trade.Id, algoId, ct);

            log.LogInformation(
                "[OKX] Trade {Id} guarded by OCO {AlgoId}: TP ${Tp} / SL ${Sl} " +
                "({TpPct:P2} / {SlPct:P2} from entry). This survives a bot restart.",
                trade.Id, algoId, takeProfit, stopLoss, takeProfitPct, stopLossPct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogCritical(ex,
                "[OKX] Trade {Id} is OPEN — {Side} {Qty} {Base} at {Lever}x — but its protective OCO " +
                "could not be placed. If the bot stops, nothing will stop it out before liquidation. " +
                "Place a stop manually or close the position.",
                trade.Id, trade.Side, trade.Quantity, instrument.BaseCcy, okxOptions.Leverage);
        }
    }

    /// <summary>
    /// Closes the row for a position the exchange no longer has, using the exchange's
    /// realised P&amp;L. A price-derived estimate understates liquidation losses, and the
    /// daily-loss breaker sums these numbers.
    /// </summary>
    private async Task SettleVanishedPositionAsync(
        BotTrade trade, OkxInstrument instrument, string positionSide, string reason,
        CancellationToken ct)
    {
        OkxPositionHistory? history = null;
        try
        {
            history = await trading.GetLastClosedPositionAsync(instrument.InstId, positionSide, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex,
                "[OKX] Could not read position history for trade {Id}; falling back to an estimate.",
                trade.Id);
        }

        // The history row must be this position's: matching open price (within 0.1%) and not
        // settled before this position opened. Otherwise the trade would be closed at another
        // trade's price. OpenedAt is used because there is no close of our own yet.
        var settledBeforeOpen =
            history?.UpdatedAt is { } settled && settled < trade.OpenedAt;

        var attributable =
            history?.OpenAvgPx is { } histOpen
            && trade.EntryPrice > 0m
            && Math.Abs(histOpen - trade.EntryPrice) / trade.EntryPrice <= 0.001m
            && !settledBeforeOpen;

        if (history?.RealisedPnl is { } realised && attributable)
        {
            // The exchange figure already nets fees and funding.
            trade.ExitPrice   = history.CloseAvgPx ?? trade.EntryPrice;
            trade.PnlUsd      = Math.Round(realised, 4);
            trade.PnlPct      = trade.NotionalUsd > 0m ? Math.Round(realised / trade.NotionalUsd, 6) : 0m;
            trade.Status      = "CLOSED";
            trade.ClosedAt    = DateTime.UtcNow;
            trade.CloseReason = history.WasLiquidated ? "LIQUIDATED" : $"{reason}_EXTERNAL";
            trade.ExitOrderId = null;
            trade.ExitAlgoId  = null;

            await repo.CloseTradeAsync(trade, ct);

            if (history.WasLiquidated)
                log.LogCritical(
                    "[OKX] Trade {Id} was LIQUIDATED on {InstId} at {Price}. Realised P&L {Pnl} USD " +
                    "(exchange figure, includes the liquidation fee and funding). Review leverage and " +
                    "stop distance before the bot opens another position.",
                    trade.Id, instrument.InstId, trade.ExitPrice, trade.PnlUsd);
            else
                log.LogWarning(
                    "[OKX] Trade {Id} was closed outside the bot on {InstId} at {Price}. " +
                    "Realised P&L {Pnl} USD (exchange figure).",
                    trade.Id, instrument.InstId, trade.ExitPrice, trade.PnlUsd);

            return;
        }

        // No attributable history. The row still has to close or it is retried forever; the
        // _UNCONFIRMED reason marks the number as a placeholder.
        log.LogError(
            "[OKX] Trade {Id} has no position on {InstId} and no history entry that can be " +
            "attributed to it ({Why}). Closing at the entry price with zero P&L so it stops being " +
            "retried; the real result is NOT recorded. Reconcile this row against the exchange by " +
            "hand.",
            trade.Id, instrument.InstId,
            history is null        ? "no entry returned"
            : settledBeforeOpen    ? $"entry settled at {history.UpdatedAt:O}, before this position " +
                                     $"opened at {trade.OpenedAt:O} — it is an earlier position"
            : !attributable        ? $"entry opened at {history.OpenAvgPx} against this position's " +
                                     $"{trade.EntryPrice}"
                                   : "entry carried no realised P&L");

        trade.ExitPrice   = trade.EntryPrice;
        trade.PnlUsd      = 0m;
        trade.PnlPct      = 0m;
        trade.Status      = "CLOSED";
        trade.ClosedAt    = DateTime.UtcNow;
        trade.CloseReason = $"{reason}_UNCONFIRMED";
        trade.ExitAlgoId  = null;

        await repo.CloseTradeAsync(trade, ct);
    }

    // ── Reconciliation ────────────────────────────────────────────────────────

    public async Task<BotTrade?> ReconcileAsync(BotTrade trade, CancellationToken ct)
    {
        if (okxOptions.DescribeRefusal() is not null) return null;

        var algoId = trade.ExitAlgoId;

        // A live position with no exchange-side guard (the arm failed at entry): re-arm it.
        if (string.IsNullOrEmpty(algoId))
        {
            var positionSide = trade.Side == "SHORT" ? "short" : "long";
            var instr        = await instruments.GetSwapAsync(trade.Symbol, ct);
            var live         = await trading.GetPositionAsync(instr.InstId, positionSide, ct);

            if (live is null)
            {
                await SettleVanishedPositionAsync(trade, instr, positionSide, "RECONCILE", ct);
                return trade;
            }

            log.LogWarning(
                "[OKX] Trade {Id} is open with no exchange-side stop — re-arming its OCO.", trade.Id);

            await ArmProtectiveExitAsync(
                trade, instr, positionSide, live.AbsContracts, GeometryFromTrade(trade), ct);
            return null;
        }

        var algo = await trading.ReadAlgoOrderAsync(algoId, ct);

        if (algo is null || algo.IsWaiting) return null;

        if (!algo.HasTriggered)
        {
            // Cancelled or failed without a fill: still open, no longer guarded.
            log.LogWarning(
                "[OKX] OCO {AlgoId} guarding trade {Id} is in state '{State}' with no fill. " +
                "The leveraged position is open and no longer protected at the exchange.",
                algoId, trade.Id, algo.State);

            trade.ExitAlgoId = null;
            await repo.UpdateExitAlgoIdAsync(trade.Id, null, ct);
            return null;
        }

        var instrument = await instruments.GetSwapAsync(trade.Symbol, ct);
        var detail     = await trading.ReadOrderAsync(instrument.InstId, algo.OrdId!, ct);

        if (detail is null || detail.FilledSize <= 0m || detail.AverageFillPrice is null)
        {
            log.LogWarning(
                "[OKX] OCO {AlgoId} for trade {Id} reports triggered but order {OrdId} shows no fill " +
                "yet. Leaving the trade open for the next cycle.",
                algoId, trade.Id, algo.OrdId);
            return null;
        }

        var exitPrice   = detail.AverageFillPrice.Value;
        var closedBase  = detail.FilledSize * instrument.ContractValue;
        var wasProfit   = trade.Side == "SHORT" ? exitPrice <= trade.EntryPrice : exitPrice >= trade.EntryPrice;
        var reason      = wasProfit ? "EXCHANGE_TP" : "EXCHANGE_SL";

        if (closedBase < trade.Quantity)
            log.LogWarning(
                "[OKX] OCO {AlgoId} for trade {Id} closed {Closed} of {Held} {Base}. The remainder " +
                "is still an open position and stops being tracked once this row closes.",
                algoId, trade.Id, closedBase, trade.Quantity, instrument.BaseCcy);

        ApplyExit(trade, closedBase, exitPrice, detail.FeeAbs, algo.OrdId!, reason);
        await ReconcileRealisedPnlAsync(
            trade, instrument, trade.Side == "SHORT" ? "short" : "long", ct);

        trade.ExitAlgoId = null;
        await repo.CloseTradeAsync(trade, ct);

        log.LogWarning(
            "[OKX] Trade {Id} was closed by the exchange ({Reason}) — OCO {AlgoId} fired at ${Price}. " +
            "PnL={Pnl:+0.0000;-0.0000} USD ({PnlPct:P2}).",
            trade.Id, reason, algoId, exitPrice, trade.PnlUsd ?? 0m, trade.PnlPct ?? 0m);

        return trade;
    }

    // ── Exit ──────────────────────────────────────────────────────────────────

    public async Task<BotTrade> CloseTradeAsync(
        BotTrade trade, decimal exitPrice, string reason, CancellationToken ct)
    {
        var refusal = okxOptions.DescribeRefusal();
        if (refusal is not null)
            throw new InvalidOperationException(
                $"Live trade {trade.Id} cannot be closed on OKX: {refusal} " +
                "The position is still open on the exchange.");

        var instrument = await instruments.GetSwapAsync(trade.Symbol, ct);
        var config     = await trading.GetAccountConfigAsync(ct);

        var positionSide = trade.Side == "SHORT" ? "short" : "long";

        // Cancel the OCO first, or two reduce-only orders race against one position.
        if (trade.ExitAlgoId is { Length: > 0 } algoId)
        {
            var cancelled = await trading.TryCancelAlgoAsync(instrument.InstId, algoId, ct);

            if (!cancelled)
            {
                // Usually the cancel failed because the OCO just fired; take its fill.
                var settled = await ReconcileAsync(trade, ct);
                if (settled is not null) return settled;

                throw new InvalidOperationException(
                    $"Could not cancel OCO {algoId} guarding trade {trade.Id}, and it has not " +
                    "triggered either. Refusing to place a second exit against the same position. " +
                    "Retrying next cycle.");
            }

            trade.ExitAlgoId = null;
        }

        // The exchange's position is the source of truth; it can differ from the row after a
        // manual close, a liquidation or another bot on the same key.
        var position = await trading.GetPositionAsync(instrument.InstId, positionSide, ct);

        if (position is null)
        {
            await SettleVanishedPositionAsync(trade, instrument, positionSide, reason, ct);
            return trade;
        }

        var contracts = OkxSizing.FloorToStep(
            trade.Quantity / instrument.ContractValue, instrument.LotSize);

        if (position.AbsContracts < contracts)
        {
            var reduced = OkxSizing.FloorToStep(position.AbsContracts, instrument.LotSize);

            log.LogWarning(
                "[OKX] Trade {Id} expects {Expected} contracts but the position holds {Actual} — " +
                "closing {Reduced}. Something outside the bot changed this position.",
                trade.Id, contracts, position.AbsContracts, reduced);

            if (reduced < instrument.MinSize)
                throw new InvalidOperationException(
                    $"Live trade {trade.Id} cannot be closed: the position holds " +
                    $"{position.AbsContracts} contracts, below the {instrument.MinSize} minimum " +
                    "order size.");

            contracts = reduced;
        }

        // Opposite side, reduce-only.
        var exitSide   = positionSide == "long" ? "sell" : "buy";
        var payloadPos = config.IsHedgeMode ? positionSide : null;

        var orderId = await trading.PlaceSwapMarketOrderAsync(
            instrument.InstId, exitSide, payloadPos, contracts, reduceOnly: true, ct);

        var fill       = await trading.WaitForFillAsync(instrument.InstId, orderId, ct);
        var closedBase = fill.FilledContracts * instrument.ContractValue;

        // A partial close keeps the trade OPEN with the remainder and re-arms its OCO,
        // since the OCO was cancelled above.
        if (fill.FilledContracts < contracts)
        {
            var residualBase = trade.Quantity - closedBase;

            log.LogWarning(
                "[OKX] Exit for trade {Id} closed {Closed} of {Asked} contracts. Keeping the trade " +
                "OPEN with the remaining {Residual} {Base} and retrying next cycle.",
                trade.Id, fill.FilledContracts, contracts, residualBase, instrument.BaseCcy);

            trade.Quantity = residualBase;
            trade.FeeUsd   = Math.Round((trade.FeeUsd ?? 0m) + fill.FeeAbs, 8);
            await repo.UpdateOpenQuantityAsync(trade.Id, residualBase, trade.FeeUsd.Value, ct);

            await ArmProtectiveExitAsync(
                trade, instrument, positionSide, contracts - fill.FilledContracts,
                GeometryFromTrade(trade), ct);

            return trade;   // Status is still OPEN — the caller must not record a close.
        }

        ApplyExit(trade, closedBase, fill.AveragePrice, fill.FeeAbs, orderId, reason);
        await ReconcileRealisedPnlAsync(trade, instrument, positionSide, ct);

        try
        {
            await repo.CloseTradeAsync(trade, ct);
        }
        catch (Exception ex)
        {
            // The row stays OPEN (the safe direction); log what is needed to fix it by hand.
            log.LogCritical(ex,
                "[OKX] CLOSED BUT NOT RECORDED — trade {Id} was closed by order {OrdId} at {Price} " +
                "(P&L {Pnl}), and the bot_trades update failed. The row still reads OPEN. " +
                "Correct it before the bot retries the exit.",
                trade.Id, orderId, fill.AveragePrice, trade.PnlUsd ?? 0m);
            throw;
        }

        log.LogInformation(
            "[OKX] CLOSE {Side} {Symbol} id={Id} {Contracts} contracts @ ${Price} reason={Reason} " +
            "fee=${Fee} PnL={Pnl:+0.0000;-0.0000} USD ({PnlPct:P2}) (signal ${Signal})",
            trade.Side, trade.Symbol, trade.Id, fill.FilledContracts, fill.AveragePrice,
            reason, trade.FeeUsd ?? 0m, trade.PnlUsd ?? 0m, trade.PnlPct ?? 0m, exitPrice);

        return trade;
    }

    /// <summary>
    /// Replaces the derived P&amp;L with the exchange's realised figure, which includes
    /// funding that the price-and-fee arithmetic cannot see. Best-effort: on any doubt the
    /// derived figure is kept and the log says funding is excluded.
    ///
    /// positions-history returns the most recent SETTLED row, which right after a close is
    /// often the previous position's. Three checks guard against crediting the wrong trade:
    /// matching open price, settlement not before this close, and a gap small enough to be
    /// funding for this hold time.
    /// </summary>
    private async Task ReconcileRealisedPnlAsync(
        BotTrade trade, OkxInstrument instrument, string positionSide, CancellationToken ct)
    {
        OkxPositionHistory? history = null;
        try
        {
            history = await trading.GetLastClosedPositionAsync(instrument.InstId, positionSide, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex,
                "[OKX] Trade {Id}: could not read position history, so P&L stays derived from price " +
                "and fees and EXCLUDES funding. The recorded result is optimistic by whatever funding " +
                "accrued over {Hours:F1}h.",
                trade.Id,
                (DateTime.UtcNow - trade.OpenedAt).TotalHours);
            return;
        }

        if (history?.RealisedPnl is not { } realised)
        {
            log.LogWarning(
                "[OKX] Trade {Id}: no position-history entry on {InstId}, so P&L stays derived and " +
                "EXCLUDES funding.",
                trade.Id, instrument.InstId);
            return;
        }

        // Check 1: the row's open price must match this position's entry.
        if (history.OpenAvgPx is { } openPx && trade.EntryPrice > 0m)
        {
            var drift = Math.Abs(openPx - trade.EntryPrice) / trade.EntryPrice;

            if (drift > 0.001m)
            {
                log.LogWarning(
                    "[OKX] Trade {Id}: the latest position-history entry on {InstId} opened at " +
                    "{HistOpen:F4} but this position opened at {Entry:F4} ({Drift:P2} apart), so it " +
                    "belongs to a different position and has been IGNORED. P&L stays derived from " +
                    "this trade's own fills and EXCLUDES funding. This is the expected case right " +
                    "after a close — the exchange has not settled the entry yet.",
                    trade.Id, instrument.InstId, openPx, trade.EntryPrice, drift);
                return;
            }
        }
        else
        {
            log.LogWarning(
                "[OKX] Trade {Id}: position-history entry on {InstId} carries no openAvgPx, so it " +
                "cannot be attributed to this position. P&L stays derived and EXCLUDES funding.",
                trade.Id, instrument.InstId);
            return;
        }

        // Check 2: a row that settled before this position closed is an earlier position.
        // Price alone is not enough, since a dip rule often re-enters at nearly the same
        // price. The tolerance is for clock skew only.
        if (trade.ClosedAt is { } closedAt && history.UpdatedAt is { } settledAt)
        {
            var skew = TimeSpan.FromSeconds(30);

            if (settledAt < closedAt - skew)
            {
                log.LogWarning(
                    "[OKX] Trade {Id}: the position-history entry on {InstId} settled at {Settled:O} " +
                    "but this position closed at {Closed:O} — {Behind:F0}s earlier, so it is a " +
                    "PREVIOUS position and has been IGNORED even though its open price is within " +
                    "tolerance ({HistOpen:F4} vs {Entry:F4}). P&L stays derived from this trade's " +
                    "own fills and EXCLUDES funding.",
                    trade.Id, instrument.InstId, settledAt, closedAt,
                    (closedAt - settledAt).TotalSeconds,
                    history.OpenAvgPx, trade.EntryPrice);
                return;
            }
        }

        var derived = trade.PnlUsd ?? 0m;
        var delta   = realised - derived;

        // Check 3: the gap must be plausible as funding plus fee rounding. Funding scales with
        // hold time, so the bound does too: 5 bps flat plus 10 bps per hour.
        var heldHours = Math.Max(0, (DateTime.UtcNow - trade.OpenedAt).TotalHours);
        var bound     = trade.NotionalUsd * (0.0005m + 0.0010m * (decimal)heldHours);

        if (trade.NotionalUsd > 0m && Math.Abs(delta) > bound)
        {
            log.LogError(
                "[OKX] Trade {Id}: the exchange figure {Realised:+0.0000;-0.0000} differs from the " +
                "derived {Derived:+0.0000;-0.0000} by {Delta:+0.0000;-0.0000}, which is {Pct:P2} of " +
                "${Notional:F2} notional over a {Hours:F1}h hold. Funding cannot account for that — " +
                "it measured ~7 bps on short holds and 63 bps over 12 hours — so the exchange figure " +
                "has been REJECTED and the derived one kept. Both keys passed, which means the " +
                "attribution guards have a case they do not cover; read the two above before trusting " +
                "this row.",
                trade.Id, realised, derived, delta,
                Math.Abs(delta) / trade.NotionalUsd, trade.NotionalUsd,
                (DateTime.UtcNow - trade.OpenedAt).TotalHours);
            return;
        }

        trade.PnlUsd = Math.Round(realised, 4);
        trade.PnlPct = trade.NotionalUsd > 0m
            ? Math.Round(realised / trade.NotionalUsd, 6)
            : 0m;

        log.LogInformation(
            "[OKX] Trade {Id} P&L reconciled to the exchange figure: {Realised:+0.0000;-0.0000} USD " +
            "against {Derived:+0.0000;-0.0000} derived, a {Delta:+0.0000;-0.0000} difference that is " +
            "funding and fee rounding the derived figure could not see.",
            trade.Id, realised, derived, delta);
    }

    /// <summary>
    /// Writes an exit onto the trade. Shared by bot-driven closes and exchange-driven ones,
    /// so both are accounted for identically. P&amp;L is signed by side; fees are already USD
    /// on a linear perp. Funding is not included here (see <see cref="ReconcileRealisedPnlAsync"/>).
    /// </summary>
    private static void ApplyExit(
        BotTrade trade, decimal closedBase, decimal exitPrice, decimal exitFeeUsd,
        string? orderId, string reason)
    {
        var grossPnl = trade.Side == "SHORT"
            ? (trade.EntryPrice - exitPrice) * closedBase
            : (exitPrice - trade.EntryPrice) * closedBase;

        var totalFeeUsd = (trade.FeeUsd ?? 0m) + exitFeeUsd;
        var pnlUsd      = Math.Round(grossPnl - totalFeeUsd, 4);

        trade.ExitPrice   = exitPrice;
        trade.PnlUsd      = pnlUsd;
        trade.PnlPct      = trade.NotionalUsd > 0m ? Math.Round(pnlUsd / trade.NotionalUsd, 6) : 0m;
        trade.Status      = "CLOSED";
        trade.ClosedAt    = DateTime.UtcNow;
        trade.CloseReason = reason;
        trade.ExitOrderId = orderId;
        trade.FeeUsd      = Math.Round(totalFeeUsd, 8);
    }
}
