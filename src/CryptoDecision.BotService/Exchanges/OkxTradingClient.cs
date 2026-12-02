namespace CryptoDecision.BotService.Exchanges;

/// <summary>
/// What an order actually did once the exchange settled it. Every figure is read back from
/// OKX rather than assumed from the request.
/// </summary>
/// <param name="FilledContracts">Contracts filled. Multiply by ctVal for base units.</param>
/// <param name="FeeAbs">Fee charged, unsigned. Quote currency (USDT) on a linear perp.</param>
public sealed record OkxFill(
    string   OrdId,
    decimal  FilledContracts,
    decimal  AveragePrice,
    decimal  FeeAbs,
    string?  FeeCcy,
    bool     FullyFilled
);

/// <summary>
/// Order placement and account reads against OKX USDT-margined perpetual swaps.
///
///  - <b>Sizes are contracts, not coins</b> (e.g. 0.01 BTC per BTC-USDT-SWAP contract).
///  - <b>Closing is reduceOnly</b>: a plain opposite order would open a position the other way.
///  - <b>posSide depends on the account</b>: hedge mode requires it, net mode rejects it, so
///    it is read from the account config rather than assumed.
/// </summary>
public sealed class OkxTradingClient(
    OkxSignedClient client,
    OkxOptions      opts,
    ILogger<OkxTradingClient> log)
{
    private OkxAccountConfig? _accountConfig;
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly HashSet<string> _leverageSet = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Null until the account config has been read; then whether this key may place orders.
    /// Lets the engine's synchronous refusal check consult it without an API call.
    /// </summary>
    public bool? CanTrade => _accountConfig?.CanTrade;

    // ── Account ───────────────────────────────────────────────────────────────

    /// <summary>Free margin balance of one currency — what a new position may commit.</summary>
    public async Task<decimal> GetAvailableAsync(string currency, CancellationToken ct)
    {
        var accounts = await client.GetPrivateAsync<OkxBalanceResponse>(
            $"/api/v5/account/balance?ccy={currency}", ct);

        var detail = accounts
            .FirstOrDefault()?.Details?
            .FirstOrDefault(d => string.Equals(d.Ccy, currency, StringComparison.OrdinalIgnoreCase));

        return detail?.Available ?? 0m;
    }

    /// <summary>Account trading configuration, fetched once. Read for posMode and permissions.</summary>
    public async Task<OkxAccountConfig> GetAccountConfigAsync(CancellationToken ct)
    {
        if (_accountConfig is not null) return _accountConfig;

        await _configGate.WaitAsync(ct);
        try
        {
            if (_accountConfig is not null) return _accountConfig;

            var configs = await client.GetPrivateAsync<OkxAccountConfig>("/api/v5/account/config", ct);
            _accountConfig = configs.FirstOrDefault()
                ?? throw new OkxApiException("NO_ACCOUNT_CONFIG",
                    "OKX returned no account configuration, so position mode is unknown.");

            log.LogInformation(
                "[OKX] Account config: posMode={PosMode} acctLv={Level} perm={Perm} " +
                "(hedge mode: {Hedge}, can trade: {CanTrade})",
                _accountConfig.PosMode, _accountConfig.AccountLevel, _accountConfig.Permissions,
                _accountConfig.IsHedgeMode, _accountConfig.CanTrade);

            return _accountConfig;
        }
        finally
        {
            _configGate.Release();
        }
    }

    /// <summary>
    /// Sets leverage for an instrument, once per process. OKX keeps leverage as instrument
    /// state that persists from whatever was set last, so it must be set explicitly.
    /// </summary>
    public async Task EnsureLeverageAsync(string instId, CancellationToken ct)
    {
        lock (_leverageSet)
            if (_leverageSet.Contains(instId)) return;

        var config = await GetAccountConfigAsync(ct);

        // Isolated margin in hedge mode keeps leverage per side and rejects the request
        // without posSide, so both sides are set. Cross margin and net mode reject posSide,
        // so it must be absent there.
        var needsPositionSide = config.IsHedgeMode
            && string.Equals(opts.MarginMode, "isolated", StringComparison.OrdinalIgnoreCase);

        var sides = needsPositionSide ? new string?[] { "long", "short" } : [null];

        foreach (var side in sides)
        {
            var payload = new Dictionary<string, object>
            {
                ["instId"]  = instId,
                ["lever"]   = OkxNum.Format(opts.Leverage),
                ["mgnMode"] = opts.MarginMode,
            };

            if (side is not null) payload["posSide"] = side;

            await client.PostPrivateAsync<OkxLeverageAck>("/api/v5/account/set-leverage", payload, ct);
        }

        lock (_leverageSet)
            _leverageSet.Add(instId);

        log.LogInformation(
            "[OKX] Leverage for {InstId} set to {Lever}x {Mode} margin{Sides}.",
            instId, opts.Leverage, opts.MarginMode,
            needsPositionSide ? " (long and short)" : "");
    }

    /// <summary>The open position on one side of an instrument, or null when flat.</summary>
    /// <param name="positionSide">
    /// "long" or "short". Required: in hedge mode both sides can be open on the same
    /// instrument at once.
    /// </param>
    public async Task<OkxPosition?> GetPositionAsync(
        string instId, string positionSide, CancellationToken ct)
    {
        var positions = await client.GetPrivateAsync<OkxPosition>(
            $"/api/v5/account/positions?instType=SWAP&instId={instId}", ct);

        var config = await GetAccountConfigAsync(ct);

        // Net mode reports one row with a signed size; the sign carries the side.
        if (!config.IsHedgeMode)
        {
            var net = positions.FirstOrDefault(p => !p.IsFlat);
            if (net is null) return null;

            var netIsLong = net.Contracts > 0m;
            return netIsLong == (positionSide == "long") ? net : null;
        }

        return positions.FirstOrDefault(p =>
            !p.IsFlat && string.Equals(p.PosSide, positionSide, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The most recent closed position on an instrument as the exchange recorded it, or null.
    /// Used when a position left without the bot placing the order (liquidation, manual close).
    /// </summary>
    public async Task<OkxPositionHistory?> GetLastClosedPositionAsync(
        string instId, string positionSide, CancellationToken ct)
    {
        var history = await client.GetPrivateAsync<OkxPositionHistory>(
            $"/api/v5/account/positions-history?instType=SWAP&instId={instId}&limit=10", ct);

        var config = await GetAccountConfigAsync(ct);

        return config.IsHedgeMode
            ? history.FirstOrDefault(h =>
                  string.Equals(h.PosSide, positionSide, StringComparison.OrdinalIgnoreCase))
            : history.FirstOrDefault();
    }

    // ── Order placement ───────────────────────────────────────────────────────

    /// <summary>
    /// Places a market order sized in contracts and returns its order id. The fill is read
    /// back separately.
    /// </summary>
    /// <param name="side">"buy" or "sell" — the direction of the order, not of the position.</param>
    /// <param name="positionSide">"long"/"short" in hedge mode; null in net mode.</param>
    /// <param name="reduceOnly">True for an exit: the order may only shrink a position, never open one.</param>
    public async Task<string> PlaceSwapMarketOrderAsync(
        string instId, string side, string? positionSide, decimal contracts, bool reduceOnly,
        CancellationToken ct)
    {
        // A client id of ours (alphanumeric, max 32) lets a timed-out placement be looked up
        // instead of re-sent blind.
        var clientOrderId = "cd" + Guid.NewGuid().ToString("N")[..24];

        // A dictionary because posSide must be absent in net mode, not null.
        var payload = new Dictionary<string, object>
        {
            ["instId"]  = instId,
            ["tdMode"]  = opts.MarginMode,
            ["side"]    = side,
            ["ordType"] = "market",
            ["sz"]      = OkxNum.Format(contracts),
            ["clOrdId"] = clientOrderId,
        };

        if (positionSide is not null) payload["posSide"]    = positionSide;
        if (reduceOnly)               payload["reduceOnly"] = true;

        var acks = await client.PostPrivateAsync<OkxOrderAck>("/api/v5/trade/order", payload, ct);

        var ack = acks.FirstOrDefault()
            ?? throw new OkxApiException("NO_ACK",
                $"OKX accepted the {side} request for {instId} but returned no order acknowledgement. " +
                $"The order may exist under clOrdId {clientOrderId} — check the exchange before retrying.");

        if (!ack.Accepted)
            throw new OkxApiException(ack.SCode ?? "UNKNOWN",
                $"OKX refused the {side} order on {instId}: sCode={ack.SCode} sMsg={ack.SMsg ?? "(none)"}");

        if (string.IsNullOrWhiteSpace(ack.OrdId))
            throw new OkxApiException("NO_ORDER_ID",
                $"OKX accepted the {side} order on {instId} without returning an ordId " +
                $"(clOrdId {clientOrderId}). Check the exchange before retrying.");

        log.LogInformation(
            "[OKX] Placed {Side} market order {OrdId} on {InstId} sz={Contracts} contracts " +
            "posSide={PosSide} reduceOnly={ReduceOnly} (clOrdId={ClOrdId}, demo={Demo})",
            side, ack.OrdId, instId, OkxNum.Format(contracts), positionSide ?? "(net)",
            reduceOnly, clientOrderId, opts.DemoTrading);

        return ack.OrdId!;
    }

    /// <summary>
    /// Outcome of trying to rest a post-only order. A result, not an exception: a post-only
    /// order that would cross is refused by design, which just means "try again next cycle".
    /// </summary>
    public sealed record PostOnlyPlacement(
        bool Placed, string? OrdId, string? RejectCode, string? RejectMessage)
    {
        public static PostOnlyPlacement Rested(string ordId) => new(true, ordId, null, null);
        public static PostOnlyPlacement Rejected(string? code, string? message) =>
            new(false, null, code ?? "UNKNOWN", message);
    }

    /// <summary>
    /// Rests a post-only limit order at <paramref name="limitPrice"/>. Post-only guarantees a
    /// maker fill or no order at all, which roughly halves the round-trip fee; the cost is
    /// that the order may never fill.
    /// </summary>
    public async Task<PostOnlyPlacement> PlaceSwapPostOnlyOrderAsync(
        string instId, string side, string? positionSide, decimal contracts,
        decimal limitPrice, bool reduceOnly, CancellationToken ct)
    {
        var clientOrderId = "cd" + Guid.NewGuid().ToString("N")[..24];

        var payload = new Dictionary<string, object>
        {
            ["instId"]  = instId,
            ["tdMode"]  = opts.MarginMode,
            ["side"]    = side,
            ["ordType"] = "post_only",
            ["px"]      = OkxNum.Format(limitPrice),
            ["sz"]      = OkxNum.Format(contracts),
            ["clOrdId"] = clientOrderId,
        };

        if (positionSide is not null) payload["posSide"]    = positionSide;
        if (reduceOnly)               payload["reduceOnly"] = true;

        List<OkxOrderAck> acks;
        try
        {
            acks = await client.PostPrivateAsync<OkxOrderAck>("/api/v5/trade/order", payload, ct);
        }
        catch (OkxApiException ex)
        {
            // Same caller response either way: abandon this entry, keep running.
            log.LogInformation(
                "[OKX] Post-only {Side} on {InstId} at {Px} was refused: {Message}",
                side, instId, OkxNum.Format(limitPrice), ex.Message);

            return PostOnlyPlacement.Rejected(ex.Code, ex.Message);
        }

        var ack = acks.FirstOrDefault();

        if (ack is null)
            // No acknowledgement is ambiguous — the order may exist — so this one throws.
            throw new OkxApiException("NO_ACK",
                $"OKX accepted the post-only {side} request for {instId} but returned no " +
                $"acknowledgement. The order may exist under clOrdId {clientOrderId} — check the " +
                "exchange before retrying.");

        if (!ack.Accepted || string.IsNullOrWhiteSpace(ack.OrdId))
        {
            log.LogInformation(
                "[OKX] Post-only {Side} on {InstId} at {Px} was not accepted: sCode={Code} sMsg={Msg}. " +
                "Most often this means the book moved and the order would have crossed — nothing is " +
                "resting, and nothing needs cleaning up.",
                side, instId, OkxNum.Format(limitPrice), ack.SCode, ack.SMsg ?? "(none)");

            return PostOnlyPlacement.Rejected(ack.SCode, ack.SMsg);
        }

        log.LogInformation(
            "[OKX] Resting post-only {Side} order {OrdId} on {InstId} at {Px} sz={Contracts} " +
            "posSide={PosSide} (clOrdId={ClOrdId}, demo={Demo})",
            side, ack.OrdId, instId, OkxNum.Format(limitPrice), OkxNum.Format(contracts),
            positionSide ?? "(net)", clientOrderId, opts.DemoTrading);

        return PostOnlyPlacement.Rested(ack.OrdId!);
    }

    /// <summary>
    /// Waits up to <paramref name="attempts"/> polls for a resting order, then cancels what is
    /// left and reports what filled. Returns null for "nothing filled" — the normal outcome of
    /// a quiet book — unlike <see cref="WaitForFillAsync"/>, which throws.
    /// </summary>
    public async Task<OkxFill?> WaitForRestingFillAsync(
        string instId, string ordId, int attempts, int delayMs, CancellationToken ct)
    {
        OkxOrderDetail? detail = null;
        var polls = Math.Max(1, attempts);

        for (var attempt = 1; attempt <= polls; attempt++)
        {
            detail = await ReadOrderAsync(instId, ordId, ct);

            if (detail is not null && detail.IsTerminal)
                break;

            if (attempt < polls)
                await Task.Delay(Math.Max(50, delayMs), ct);
        }

        if (detail is null)
            throw new OkxApiException("ORDER_NOT_FOUND",
                $"OKX order {ordId} on {instId} could not be read back. Check the exchange: " +
                "the order may be resting and unmanaged.");

        if (!detail.IsTerminal)
        {
            // Cancel rather than leave it: an unwatched order can still fill into a position
            // with no stop.
            await TryCancelAsync(instId, ordId, ct);

            // Re-read: cancelling is what settles accFillSz on a partial fill.
            detail = await ReadOrderAsync(instId, ordId, ct) ?? detail;
        }

        var filled = detail.FilledSize;
        var price  = detail.AverageFillPrice ?? 0m;

        if (filled <= 0m || price <= 0m)
        {
            log.LogInformation(
                "[OKX] Resting order {OrdId} on {InstId} ended '{State}' with nothing filled. " +
                "No position was opened.", ordId, instId, detail.State);

            return null;
        }

        var requested = OkxNum.Parse(detail.SzRaw);

        if (requested > 0m && filled < requested)
            log.LogWarning(
                "[OKX] Resting order {OrdId} on {InstId} filled {Filled} of {Requested} contracts " +
                "before being cancelled.", ordId, instId, filled, requested);

        return new OkxFill(
            OrdId:           ordId,
            FilledContracts: filled,
            AveragePrice:    price,
            FeeAbs:          detail.FeeAbs,
            FeeCcy:          detail.FeeCcy,
            FullyFilled:     requested <= 0m || filled >= requested);
    }

    // ── Fill resolution ───────────────────────────────────────────────────────

    /// <summary>
    /// Polls an order until it is terminal, then reports what it did. A market order still
    /// resting at the end of the window is cancelled, so it cannot fill unwatched.
    /// </summary>
    public async Task<OkxFill> WaitForFillAsync(string instId, string ordId, CancellationToken ct)
    {
        var attempts = Math.Max(1, opts.FillPollAttempts);
        OkxOrderDetail? detail = null;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            detail = await ReadOrderAsync(instId, ordId, ct);

            if (detail is not null && detail.IsTerminal)
                break;

            if (attempt < attempts)
                await Task.Delay(Math.Max(50, opts.FillPollDelayMs), ct);
        }

        if (detail is null)
            throw new OkxApiException("ORDER_NOT_FOUND",
                $"OKX order {ordId} on {instId} could not be read back after placement. " +
                "Check the exchange: the order may be live and unmanaged.");

        if (!detail.IsTerminal)
        {
            log.LogWarning(
                "[OKX] Order {OrdId} on {InstId} still {State} after {Attempts} polls — cancelling the remainder.",
                ordId, instId, detail.State, attempts);

            await TryCancelAsync(instId, ordId, ct);

            // Re-read: cancelling is what settles accFillSz on a partial fill.
            detail = await ReadOrderAsync(instId, ordId, ct) ?? detail;
        }

        var filled = detail.FilledSize;
        var price  = detail.AverageFillPrice ?? 0m;

        if (filled <= 0m || price <= 0m)
            throw new OkxApiException("NOT_FILLED",
                $"OKX order {ordId} on {instId} ended '{detail.State}' with nothing filled " +
                $"(accFillSz='{detail.AccFillSzRaw}', avgPx='{detail.AvgPxRaw}').");

        var requested = OkxNum.Parse(detail.SzRaw);
        var complete  = requested <= 0m || filled >= requested;

        if (!complete)
            log.LogWarning(
                "[OKX] Order {OrdId} on {InstId} filled {Filled} of {Requested} contracts.",
                ordId, instId, filled, requested);

        return new OkxFill(
            OrdId:           ordId,
            FilledContracts: filled,
            AveragePrice:    price,
            FeeAbs:          detail.FeeAbs,
            FeeCcy:          detail.FeeCcy,
            FullyFilled:     complete);
    }

    /// <summary>Reads one order's current state.</summary>
    public async Task<OkxOrderDetail?> ReadOrderAsync(string instId, string ordId, CancellationToken ct)
    {
        var found = await client.GetPrivateAsync<OkxOrderDetail>(
            $"/api/v5/trade/order?instId={instId}&ordId={ordId}", ct);
        return found.FirstOrDefault();
    }

    /// <summary>
    /// Best-effort cancel. Failing because the order just filled is the expected race, so the
    /// error is swallowed and the caller re-reads the order.
    /// </summary>
    private async Task TryCancelAsync(string instId, string ordId, CancellationToken ct)
    {
        try
        {
            await client.PostPrivateAsync<OkxOrderAck>(
                "/api/v5/trade/cancel-order", new { instId, ordId }, ct);
        }
        catch (OkxApiException ex)
        {
            log.LogInformation(
                "[OKX] Cancel of {OrdId} on {InstId} did not apply ({Code}: {Message}) — " +
                "re-reading the order instead.", ordId, instId, ex.Code, ex.Message);
        }
    }

    // ── Exchange-side protective orders ───────────────────────────────────────

    /// <summary>
    /// Places a reduce-only OCO that takes profit or stops out, whichever triggers first —
    /// the only protection that survives this process dying. Both legs use ordPx = -1
    /// (market once triggered), because a limit stop may never fill in a fast move.
    /// </summary>
    public async Task<string> PlaceOcoExitAsync(
        string instId, string? positionSide, decimal contracts,
        decimal takeProfitTrigger, decimal stopLossTrigger, CancellationToken ct)
    {
        var clientOrderId = "cd" + Guid.NewGuid().ToString("N")[..24];

        // A long is closed by selling, a short by buying.
        var exitSide = positionSide switch
        {
            "long"  => "sell",
            "short" => "buy",
            _       => throw new ArgumentException(
                           $"positionSide must be 'long' or 'short' to size an exit, got '{positionSide}'.",
                           nameof(positionSide)),
        };

        var payload = new Dictionary<string, object>
        {
            ["instId"]      = instId,
            ["tdMode"]      = opts.MarginMode,
            ["side"]        = exitSide,
            ["ordType"]     = "oco",
            ["sz"]          = OkxNum.Format(contracts),
            ["reduceOnly"]  = true,
            ["algoClOrdId"] = clientOrderId,
            ["tpTriggerPx"] = OkxNum.Format(takeProfitTrigger),
            ["tpOrdPx"]     = "-1",
            ["slTriggerPx"] = OkxNum.Format(stopLossTrigger),
            ["slOrdPx"]     = "-1",
        };

        // posSide only in hedge mode.
        var config = await GetAccountConfigAsync(ct);
        if (config.IsHedgeMode) payload["posSide"] = positionSide!;

        var acks = await client.PostPrivateAsync<OkxAlgoAck>("/api/v5/trade/order-algo", payload, ct);

        var ack = acks.FirstOrDefault()
            ?? throw new OkxApiException("NO_ALGO_ACK",
                $"OKX returned no acknowledgement for the OCO exit on {instId} " +
                $"(algoClOrdId {clientOrderId}).");

        if (!ack.Accepted)
            throw new OkxApiException(ack.SCode ?? "UNKNOWN",
                $"OKX refused the OCO exit on {instId}: sCode={ack.SCode} sMsg={ack.SMsg ?? "(none)"}");

        if (string.IsNullOrWhiteSpace(ack.AlgoId))
            throw new OkxApiException("NO_ALGO_ID",
                $"OKX accepted the OCO exit on {instId} without returning an algoId " +
                $"(algoClOrdId {clientOrderId}).");

        log.LogInformation(
            "[OKX] OCO exit {AlgoId} on {InstId}: {Side} {Contracts} contracts TP={Tp} SL={Sl}",
            ack.AlgoId, instId, exitSide, OkxNum.Format(contracts),
            OkxNum.Format(takeProfitTrigger), OkxNum.Format(stopLossTrigger));

        return ack.AlgoId!;
    }

    /// <summary>Reads an OCO order's state, or null if OKX no longer lists it.</summary>
    public async Task<OkxAlgoOrder?> ReadAlgoOrderAsync(string algoId, CancellationToken ct)
    {
        var found = await client.GetPrivateAsync<OkxAlgoOrder>(
            $"/api/v5/trade/order-algo?algoId={algoId}&ordType=oco", ct);
        return found.FirstOrDefault();
    }

    /// <summary>
    /// Cancels an OCO order, returning true when it is cancelled or was already not live.
    /// Not swallowed like an order cancel: closing a position while its OCO is still armed
    /// would leave an order queued against a position that no longer exists.
    /// </summary>
    public async Task<bool> TryCancelAlgoAsync(string instId, string algoId, CancellationToken ct)
    {
        try
        {
            // This endpoint takes an array — one entry per order.
            var acks = await client.PostPrivateAsync<OkxAlgoAck>(
                "/api/v5/trade/cancel-algos", new[] { new { algoId, instId } }, ct);

            var ack = acks.FirstOrDefault();
            if (ack is null || ack.Accepted)
            {
                log.LogInformation("[OKX] Cancelled OCO {AlgoId} on {InstId}.", algoId, instId);
                return true;
            }

            log.LogWarning(
                "[OKX] Cancel of OCO {AlgoId} on {InstId} was refused: sCode={Code} sMsg={Msg}",
                algoId, instId, ack.SCode, ack.SMsg);
            return false;
        }
        catch (OkxApiException ex)
        {
            log.LogWarning(
                "[OKX] Cancel of OCO {AlgoId} on {InstId} failed ({Code}: {Message}).",
                algoId, instId, ex.Code, ex.Message);
            return false;
        }
    }

    // ── Market data ───────────────────────────────────────────────────────────

    /// <summary>Last traded price on OKX, or null when the ticker is unavailable.</summary>
    public async Task<decimal?> GetLastPriceAsync(string instId, CancellationToken ct)
    {
        var tickers = await client.GetPublicAsync<OkxTicker>(
            $"/api/v5/market/ticker?instId={instId}", ct);
        return tickers.FirstOrDefault()?.Last;
    }

    /// <summary>Top of book, for placing a resting order. Null when there is no ticker.</summary>
    public async Task<OkxTicker?> GetQuoteAsync(string instId, CancellationToken ct)
    {
        var tickers = await client.GetPublicAsync<OkxTicker>(
            $"/api/v5/market/ticker?instId={instId}", ct);
        return tickers.FirstOrDefault();
    }
}
