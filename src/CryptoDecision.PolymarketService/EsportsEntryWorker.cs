using System.Globalization;
using CryptoDecision.PolymarketService.Polymarket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// Rests a 1c buy on the collapsing side of a liquid esports match, optionally with a
/// take-profit ladder. Resting, not taking: the price usually gaps straight through the band.
/// </summary>
public sealed class EsportsEntryWorker(
    GammaClient gamma,
    ClobClient clob,
    ChainClient chain,
    DataApiClient dataApi,
    IOptions<PolymarketOptions> options,
    ILogger<EsportsEntryWorker> log) : BackgroundService
{
    private readonly PolymarketOptions _opt = options.Value;

    /// <summary>"tokenId|level" for every level already acted on — resting or filled.</summary>
    private readonly HashSet<string> _placed = [];

    /// <summary>conditionId to the token committed to. Blocks the other side when RestBothSides is off.</summary>
    private readonly Dictionary<string, string> _committedSide = [];

    /// <summary>orderId to the token it rests on, so orders on finished matches can be cancelled.</summary>
    private readonly Dictionary<string, string> _restingOrders = [];

    /// <summary>Orders this process placed, kept until accounted for; the only way to tell a fill from a cancel.</summary>
    private readonly Dictionary<string, (string TokenId, decimal Level, string Game)> _ourOrders = [];

    /// <summary>Orders missing on one sync; the position feed lags the book, so two syncs are required.</summary>
    private readonly HashSet<string> _missingOnce = [];

    /// <summary>Sides seen under the arming floor this cycle, for the cycle log.</summary>
    private int _skippedBelowBand;

    private IReadOnlyList<EsportsMarket> _markets = [];
    private DateTimeOffset _marketsAt = DateTimeOffset.MinValue;
    private DateTimeOffset _syncedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCycleLog = DateTimeOffset.MinValue;

    private int _ordersSent;

    private DateOnly _spendDay = DateOnly.FromDateTime(DateTime.UtcNow);
    private decimal _committedToday;

    /// <summary>When a take-profit sell for a token was last rejected; retried after two minutes.</summary>
    private readonly Dictionary<string, DateTimeOffset> _takeProfitAt = [];

    /// <summary>
    /// Shares put up for sale per token and rung. A filled rung leaves the book before the feeds
    /// show the sale; without this ledger that gap would sell the rung twice.
    /// </summary>
    private readonly Dictionary<string, Dictionary<decimal, decimal>> _takeProfitPlaced = [];

    /// <summary>Per token contract and exchange: approval to move our outcome tokens, and when it was read.</summary>
    private readonly Dictionary<string, (bool Approved, DateTimeOffset At)> _approvals = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset _approvalWarnedAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        log.LogInformation(
            "Esports entry bot starting. Mode={Mode} Stake={Stake} Levels=[{Levels}] MinVolume=${Volume} Games=[{Games}] DailyCap=${Cap} BothSides={Both} TakeProfit={TakeProfit}",
            _opt.DryRun ? "DRY RUN (no orders sent)" : "LIVE (real money)",
            _opt.StakeSummary(), string.Join(", ", _opt.EntryPrices), _opt.MinVolumeUsd,
            string.Join(", ", _opt.Games), _opt.MaxDailyUsd, _opt.RestBothSides,
            _opt.TakeProfitGames.Count == 0
                ? "off (hold to resolution)"
                : string.Join(", ", _opt.TakeProfitGames) + ": " +
                  string.Join(" + ", _opt.TakeProfitLadder.Select(r => $"{r.Fraction:P0} @ {r.Price}")));

        log.LogInformation("Arming thresholds: {Arm}", _opt.ArmSummary());

        // Throws, not returns: a returned BackgroundService leaves the container "Up" with a dead bot.
        await PreflightAsync(ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Scan cycle failed; retrying next tick");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_opt.ScanIntervalSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        log.LogInformation("Esports entry bot stopped. {Sent} orders sent this run, ${Committed} committed today",
            _ordersSent, _committedToday);
    }

    /// <summary>Proves the wallet before the first order; skipped in dry-run without a key.</summary>
    private async Task PreflightAsync(CancellationToken ct)
    {
        if (_opt.DryRun)
        {
            log.LogWarning("DRY RUN: scanning and deciding, but no order will ever be sent. " +
                           "Set Polymarket__DryRun=false once the preflight numbers below look right.");

            if (string.IsNullOrWhiteSpace(_opt.PrivateKey)) return;
        }

        try
        {
            await clob.ConnectAsync(ct);
        }
        catch (Exception ex) when (_opt.DryRun)
        {
            log.LogError(ex, "Could not connect to the CLOB with this wallet; continuing because this is a dry run");
            return;
        }

        // The CLOB figure is legacy USDC.e and reads zero for pUSD; the on-chain figure is the gate.
        var (clobBalance, clobAllowance) = await clob.GetBalanceAllowanceAsync(ct);
        var onChain = await chain.ReadAccountStateAsync(_opt.ExchangeAddress, clob.HolderAddress, ct);

        var balance = onChain.Balance ?? clobBalance;
        var allowance = onChain.Allowance ?? clobAllowance;

        log.LogInformation(
            "Preflight: signer={Signer} holder={Holder} signatureType={SigType} exchange={Exchange} " +
            "collateral={Collateral} ({Symbol}) balance={Balance} allowance={Allowance} [clob reported {ClobBalance}/{ClobAllowance}]",
            clob.SignerAddress, clob.HolderAddress, _opt.SignatureType, _opt.ExchangeAddress,
            onChain.CollateralToken ?? "unknown", onChain.Symbol ?? "?",
            balance?.ToString("0.00") ?? "unknown",
            allowance is null ? "unknown" : allowance > 1_000_000_000m ? "unlimited" : allowance.Value.ToString("0.00"),
            clobBalance?.ToString("0.00") ?? "?", clobAllowance?.ToString("0.00") ?? "?");

        // For non-EOA types the funds never sit at the wallet address itself.
        if (_opt.SignatureType != 0 &&
            string.Equals(clob.SignerAddress, clob.HolderAddress, StringComparison.OrdinalIgnoreCase))
        {
            log.LogError(
                "Polymarket__FunderAddress ({Holder}) is the same as the wallet address. For signature " +
                "type {SigType} it must be the Polymarket address from the Deposit page, which is a " +
                "different address. If this wallet has never been connected to polymarket.com it does " +
                "not have one yet - sign in there once to create it.",
                clob.HolderAddress, _opt.SignatureType);

            if (!_opt.DryRun) throw new InvalidOperationException("FunderAddress is the wallet address; see the error above");
        }

        if (balance is 0)
        {
            log.LogError(
                "Holder {Holder} holds no collateral that exchange {Exchange} can spend. Either the " +
                "account is genuinely empty, or it is funded on different rails than this exchange " +
                "settles in — Polymarket runs USDC.e and pUSD exchanges side by side. Check " +
                "Polymarket__ExchangeAddress against the token the account actually holds.",
                clob.HolderAddress, _opt.ExchangeAddress);

            if (!_opt.DryRun) throw new InvalidOperationException("no spendable collateral; see the error above");
        }

        if (allowance is 0)
        {
            log.LogError(
                "Holder {Holder} has not approved exchange {Exchange} to move its collateral. Orders " +
                "would rest and never fill. Either make one manual trade on polymarket.com with this " +
                "wallet, or point Polymarket__ExchangeAddress at the exchange the account IS approved for.",
                clob.HolderAddress, _opt.ExchangeAddress);

            if (!_opt.DryRun) throw new InvalidOperationException("exchange not approved to move collateral; see the error above");
        }

        await SyncWithExchangeAsync(ct);
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        RollDailyBudget();

        var now = DateTimeOffset.UtcNow;

        if (now - _marketsAt > TimeSpan.FromSeconds(_opt.MarketRefreshSeconds))
        {
            _markets = await gamma.FetchMarketsAsync(ct);
            _marketsAt = now;

            // Markets that just left the eligible set are finished matches.
            await CancelOrdersOnFinishedMarketsAsync(ct);
        }

        if (now - _syncedAt > TimeSpan.FromSeconds(_opt.PositionRefreshSeconds))
            await SyncWithExchangeAsync(ct);

        if (_markets.Count == 0) return;

        // Only markets with at least one unplaced level can produce an order.
        var open = _markets.Where(HasWorkLeft).ToList();
        if (open.Count == 0) return;

        var books = await clob.GetBooksAsync(open.SelectMany(m => m.TokenIds).Distinct().ToList(), ct);
        var placed = 0;
        var armed = 0;
        var nearest = 1m;
        var nearestOn = "";

        // Why armed sides placed nothing, to tell a waiting bot from a broken one.
        var tooLate = 0;
        var alreadyDone = 0;
        _skippedBelowBand = 0;

        foreach (var market in open)
        {
            foreach (var t in market.TokenIds)
                if (books.TryGetValue(t, out var b) && b.BestAsk is { } a && a < nearest)
                {
                    nearest = a;
                    nearestOn = market.Question;
                }

            foreach (var (tokenId, outcome) in ChooseSides(market, books))
            {
                armed++;

                foreach (var level in _opt.EntryPrices)
                {
                    if (!books.TryGetValue(tokenId, out var book)) continue;

                    if (_placed.Contains(Key(tokenId, level))) { alreadyDone++; continue; }

                    // Must rest, not cross: an ask at or below the level would fill as a taker.
                    var ask = book.BestAsk;
                    if (ask is null) continue;
                    if (ask.Value <= level) { tooLate++; continue; }

                    if (await TryPlaceAsync(market, tokenId, outcome, level, ask.Value, ct)) placed++;
                }
            }
        }

        // Cycles that placed an order are always logged; quiet ones once a minute.
        var quiet = placed == 0 && DateTimeOffset.UtcNow - _lastCycleLog < TimeSpan.FromSeconds(60);
        if (quiet) return;
        _lastCycleLog = DateTimeOffset.UtcNow;

        log.LogInformation(
            "Cycle: {Markets} in play, {Open} watched, {Armed} inside the band {Arm} -> {Placed} placed " +
            "({TooLate} already below the level, {Done} done earlier, {Gapped} under the floor). " +
            "{Resting} resting, ${Committed} today. Lowest ask {Nearest} on {Where}",
            _markets.Count, open.Count, armed, _opt.ArmSummary(), placed, tooLate, alreadyDone, _skippedBelowBand,
            _restingOrders.Count, _committedToday,
            nearest < 1m ? nearest.ToString("0.###") : "none",
            nearest < 1m ? nearestOn : "-");
    }

    /// <summary>Whether a market has an unplaced level left on a side we may still act on.</summary>
    private bool HasWorkLeft(EsportsMarket m)
    {
        var candidates = !_opt.RestBothSides && _committedSide.TryGetValue(m.ConditionId, out var side)
            ? m.TokenIds.Where(t => t == side)
            : m.TokenIds;

        return candidates.Any(t => _opt.EntryPrices.Any(l => !_placed.Contains(Key(t, l))));
    }

    /// <summary>
    /// Sides whose ask is inside the arming band (<see cref="PolymarketOptions.ArmFloorFor"/> to
    /// <see cref="PolymarketOptions.ArmFor"/>), cheapest first.
    /// </summary>
    private IEnumerable<(string TokenId, string Outcome)> ChooseSides(EsportsMarket market, IReadOnlyDictionary<string, OrderBook> books)
    {
        var sides = new List<(string TokenId, string Outcome, decimal Ask)>();
        for (var i = 0; i < market.TokenIds.Count; i++)
        {
            var token = market.TokenIds[i];
            if (!books.TryGetValue(token, out var book) || book.BestAsk is null) continue;
            sides.Add((token, i < market.Outcomes.Count ? market.Outcomes[i] : $"#{i}", book.BestAsk.Value));
        }

        if (sides.Count == 0) yield break;

        // With RestBothSides off, stay on the committed side whatever its price does.
        if (!_opt.RestBothSides && _committedSide.TryGetValue(market.ConditionId, out var committed))
        {
            var held = sides.FirstOrDefault(s => s.TokenId == committed);
            if (held.TokenId is not null) yield return (held.TokenId, held.Outcome);
            yield break;
        }

        var arm = _opt.ArmFor(market.Game);
        var floor = _opt.ArmFloorFor(market.Game);

        // Below the floor usually means the map is already over.
        if (floor > 0m)
            _skippedBelowBand += sides.Count(s => s.Ask < floor && s.Ask > 0m);

        var collapsing = sides
            .Where(s => s.Ask <= arm && s.Ask >= floor)
            .OrderBy(s => s.Ask)
            .ToList();
        if (collapsing.Count == 0) yield break;

        foreach (var s in _opt.RestBothSides ? collapsing : collapsing.Take(1))
            yield return (s.TokenId, s.Outcome);
    }

    private async Task<bool> TryPlaceAsync(
        EsportsMarket market, string tokenId, string outcome, decimal level, decimal ask, CancellationToken ct)
    {
        // Read per order (the night schedule changes it); whole shares, so the stake is a ceiling.
        var stake = _opt.StakeFor(DateTimeOffset.UtcNow, market.Game);

        var shares = Math.Floor(stake / level);
        if (shares < PolymarketOptions.MinOrderShares)
        {
            log.LogWarning("Stake ${Stake} at {Level} is only {Shares} whole shares, under Polymarket's {Min}-share minimum; skipping",
                stake, level, shares, PolymarketOptions.MinOrderShares);
            return false;
        }

        var notional = shares * level;

        if (_opt.MaxDailyUsd > 0 && _committedToday + notional > _opt.MaxDailyUsd)
        {
            log.LogWarning("Daily cap of ${Cap} reached (${Committed} committed); skipping {Question}",
                _opt.MaxDailyUsd, _committedToday, market.Question);
            return false;
        }

        if (_opt.DryRun)
        {
            log.LogInformation(
                "WOULD REST {Shares} x {Outcome} @ {Level} (ask now {Ask}, costs ${Notional}) | {Game} | vol ${Volume} | {Question}",
                shares, outcome, level, ask, notional, market.Game, market.VolumeUsd.ToString("0"), market.Question);

            Commit(market, tokenId, level, orderId: null);
            _committedToday += notional;
            return true;
        }

        var result = await clob.PlaceRestingBuyAsync(tokenId, level, shares, market.NegRisk, ct);

        if (!result.Ok)
        {
            log.LogWarning("Order rejected for {Outcome} @ {Level} on {Question}: {Error}",
                outcome, level, market.Question, result.Error);
            return false;
        }

        _committedToday += notional;
        _ordersSent++;
        Commit(market, tokenId, level, result.OrderId);

        log.LogInformation(
            "RESTING {Shares} x {Outcome} @ {Level} (costs ${Notional}) | ask now {Ask} | {Game} | vol ${Volume} | order {OrderId} | {Question}",
            shares, outcome, level, notional, ask, market.Game, market.VolumeUsd.ToString("0"), result.OrderId, market.Question);

        if (result.FilledShares > 0)
            log.LogInformation("  ...and {Filled} shares filled immediately for ${Notional}",
                result.FilledShares, result.NotionalUsd.ToString("0.0000"));

        return true;
    }

    /// <summary>Records a placement and pins the market to this side (read only when RestBothSides is off).</summary>
    private void Commit(EsportsMarket market, string tokenId, decimal level, string? orderId)
    {
        _placed.Add(Key(tokenId, level));
        _committedSide[market.ConditionId] = tokenId;
        if (!string.IsNullOrEmpty(orderId))
        {
            _restingOrders[orderId] = tokenId;

            // Game captured now: the market may have left the scan when the order goes missing.
            _ourOrders[orderId] = (tokenId, level, market.Game);
        }
    }

    /// <summary>
    /// Rebuilds holdings and resting orders from the exchange: the duplicate-entry defence, and
    /// why no database is needed.
    /// </summary>
    private async Task SyncWithExchangeAsync(CancellationToken ct)
    {
        var address = clob.HolderAddress;
        if (string.IsNullOrWhiteSpace(address)) return;

        var ok = true;
        var ordersRead = false;
        var sells = new List<OpenOrder>();
        var positions = new List<ExchangePosition>();

        // Book first, positions second: a fill between the reads then shows as held, not cancelled.
        try
        {
            var orders = await clob.GetOpenOrdersAsync(ct);
            _restingOrders.Clear();

            foreach (var o in orders)
            {
                // Take-profits are kept apart so entry management (re-arm, cancels) never touches them.
                if (o.Side == "SELL") { sells.Add(o); continue; }
                if (o.Side != "BUY") continue;

                // The favourite ladder's bids: not ours to track, re-arm or cancel.
                if (_opt.IsLadderOrderPrice(o.Price)) continue;
                _restingOrders[o.Id] = o.TokenId;
                _placed.Add(Key(o.TokenId, o.Price));

                _missingOnce.Remove(o.Id);
            }

            ordersRead = true;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Open order sync failed; keeping the previous picture");
            ok = false;
        }

        var held = new HashSet<string>();
        var heldIsComplete = true;

        try
        {
            foreach (var p in await dataApi.GetPositionsAsync(address, ct))
            {
                _committedSide[p.ConditionId] = p.TokenId;
                held.Add(p.TokenId);
                positions.Add(p);

                // A position does not say which level bought it, so block them all.
                foreach (var level in _opt.EntryPrices) _placed.Add(Key(p.TokenId, level));
            }
        }
        catch (Exception ex)
        {
            // A failed read must never look like "holding nothing".
            log.LogWarning(ex, "Position sync failed; keeping the previous picture");
            heldIsComplete = false;
            ok = false;
        }

        // Both need both reads: half a picture risks a double buy or a double sell.
        var rearmed = ordersRead && heldIsComplete ? ReleaseVanishedOrders(held) : 0;
        var takeProfits = ordersRead && heldIsComplete ? await PlaceTakeProfitsAsync(address, positions, sells, ct) : 0;

        log.LogInformation(
            "Exchange sync: {Resting} resting orders, {Markets} markets blocked from re-entry, {Rearmed} re-armed, {Pending} awaiting a second look, {TakeProfitResting} take-profit tokens resting, {TakeProfitPlaced} take-profit sells placed",
            _restingOrders.Count, _committedSide.Count, rearmed, _missingOnce.Count, sells.Select(o => o.TokenId).Distinct().Count(), takeProfits);

        // Only a clean sync advances the clock, so a failure retries next cycle.
        if (ok) _syncedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Covers held take-profit positions with their ladder as soon as shares exist, even mid-fill.
    /// Each rung targets its fraction of the original position (held + sold) and only the shortfall
    /// is placed, capped by the ledger, the exchange's resting/sold shares, and unreserved holdings.
    /// </summary>
    private async Task<int> PlaceTakeProfitsAsync(
        string address, IReadOnlyList<ExchangePosition> positions, IReadOnlyList<OpenOrder> sells, CancellationToken ct)
    {
        if (_opt.TakeProfitGames.Count == 0 || _opt.DryRun) return 0;

        var now = DateTimeOffset.UtcNow;
        var candidates = new List<(ExchangePosition Position, EsportsMarket Market)>();

        foreach (var p in positions)
        {
            if (_takeProfitAt.TryGetValue(p.TokenId, out var at) && now - at < TimeSpan.FromMinutes(2)) continue;

            // A market no longer in the scan is over; nothing to sell into.
            var market = _markets.FirstOrDefault(m => m.TokenIds.Contains(p.TokenId));
            if (market is null || !_opt.TakeProfitGames.Contains(market.Game)) continue;

            candidates.Add((p, market));
        }

        if (candidates.Count == 0) return 0;

        var trades = await dataApi.GetTradesByTokenAsync(address, ct);
        if (trades is null) return 0;

        static decimal Floor2(decimal v) => Math.Floor(v * 100m) / 100m;
        static decimal Remaining(OpenOrder o) => Math.Max(0m, o.OriginalSize - o.SizeMatched);

        var placed = 0;

        foreach (var (p, market) in candidates)
        {
            if (OwnShares(p, trades[p.TokenId]) is not { } own || own.Held < PolymarketOptions.MinOrderShares) continue;

            var tokenSells = sells.Where(o => o.TokenId == p.TokenId && (!own.Shared || _opt.IsOneCentSalePrice(o.Price))).ToList();
            var soldShares = own.Sold;
            var original = own.Held + soldShares;
            var available = Floor2(own.Held - tokenSells.Sum(Remaining));
            var ledger = _takeProfitPlaced.TryGetValue(p.TokenId, out var l) ? l : _takeProfitPlaced[p.TokenId] = [];

            // Plan every rung first, so the approval read is only paid when something is needed.
            // Sales are attributed cheapest rung first, the order rungs fill in.
            var soldLeft = soldShares;
            var plan = new List<(decimal Price, decimal Fraction, decimal Need, decimal Covered)>();
            foreach (var (price, fraction) in _opt.TakeProfitLadder)
            {
                var target = Floor2(original * fraction);
                var resting = tokenSells.Where(o => Math.Abs(o.Price - price) < 0.0005m).Sum(Remaining);
                var soldHere = Math.Min(soldLeft, Math.Max(0m, target - resting));
                soldLeft -= soldHere;

                var covered = Math.Max(ledger.GetValueOrDefault(price), resting + soldHere);
                var need = Floor2(target - covered);
                if (need >= PolymarketOptions.MinOrderShares) plan.Add((price, fraction, need, covered));
            }

            if (plan.Count == 0 || available < PolymarketOptions.MinOrderShares) continue;

            var exchange = clob.ExchangeAddressFor(p.TokenId, market.NegRisk);
            if (!await ExchangeMayMoveOutcomeTokensAsync(clob.OutcomeTokenContractFor(p.TokenId), exchange, address, ct)) continue;

            var index = market.TokenIds.ToList().IndexOf(p.TokenId);
            var outcome = index >= 0 && index < market.Outcomes.Count ? market.Outcomes[index] : p.Outcome;

            foreach (var (price, fraction, need, covered) in plan)
            {
                var shares = Math.Min(need, available);
                if (shares < PolymarketOptions.MinOrderShares) break;

                var result = await clob.PlaceRestingSellAsync(p.TokenId, price, shares, market.NegRisk, ct);
                if (result.Ok)
                {
                    placed++;
                    available -= shares;
                    ledger[price] = covered + shares;
                    log.LogInformation(
                        "TAKE-PROFIT SELL {Shares} x {Outcome} @ {Price} (rung {Fraction:P0} of {Original} original, {Held} held) | {Game} | order {OrderId} | {Question}",
                        shares, outcome, price, fraction, original, own.Held, market.Game, result.OrderId, market.Question);
                }
                else
                {
                    _takeProfitAt[p.TokenId] = now;
                    log.LogWarning("Take-profit sell rejected for {Outcome} @ {Price} on {Question}: {Error}",
                        outcome, price, market.Question, result.Error);
                    break;
                }
            }
        }

        return placed;
    }

    /// <summary>
    /// The part of a position the 1c entries bought: held now, and sold so far. On a token the
    /// both-sides buy also filled (Shared), that buy and its sales are left out;
    /// <see cref="FavouriteLadderWorker"/> sells them. Null when the favourite ladder bought the
    /// token, as it runs its own take-profit on all of it.
    /// </summary>
    private (decimal Held, decimal Sold, bool Shared)? OwnShares(ExchangePosition p, IEnumerable<Trade> trades)
    {
        var aboveEntry = _opt.EntryPrices.Max() + 0.005m;
        decimal sold = 0m, otherBought = 0m, otherSold = 0m;

        foreach (var t in trades)
        {
            if (t.Side == "SELL")
            {
                if (_opt.IsOneCentSalePrice(t.Price)) sold += t.Size; else otherSold += t.Size;
            }
            else if (t.Side == "BUY" && t.Price > aboveEntry)
            {
                if (!_opt.IsBothSidesPrice(t.Price)) return null;
                otherBought += t.Size;
            }
        }

        if (otherBought == 0m)
            return p.AvgPrice > aboveEntry ? null : (p.Size, sold + otherSold, false);

        return (p.Size - Math.Max(0m, otherBought - otherSold), sold, true);
    }

    /// <summary>
    /// Whether the exchange may move our outcome tokens, checked on the contract that holds the
    /// token (v1 and v2 differ). Cached ten minutes, so a new approval needs no restart.
    /// </summary>
    private async Task<bool> ExchangeMayMoveOutcomeTokensAsync(string tokenContract, string exchange, string owner, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var key = tokenContract + "|" + exchange;
        if (_approvals.TryGetValue(key, out var c) && now - c.At < TimeSpan.FromMinutes(10)) return c.Approved;

        var approved = await chain.IsApprovedForAllAsync(tokenContract, owner, exchange, ct);
        if (approved is null) return false;   // no RPC answered: try again next sync, cache nothing

        _approvals[key] = (approved.Value, now);

        if (!approved.Value && now - _approvalWarnedAt > TimeSpan.FromHours(1))
        {
            _approvalWarnedAt = now;
            log.LogWarning(
                "Take-profit skipped: exchange {Exchange} is not approved on token contract {TokenContract} to move this wallet's outcome tokens. " +
                "Selling a position of that market version once on polymarket.com grants it; the bot picks it up within ten minutes",
                exchange, tokenContract);
        }

        return approved.Value;
    }

    /// <summary>
    /// Re-opens levels whose orders the exchange cancelled, for games in ReArmGames. An order counts
    /// as cancelled only if missing two syncs running and its token is not held (a fill leaves a position).
    /// </summary>
    private int ReleaseVanishedOrders(IReadOnlySet<string> heldTokens)
    {
        if (_opt.ReArmGames.Count == 0) { _ourOrders.Clear(); _missingOnce.Clear(); return 0; }

        var rearmed = 0;

        foreach (var (orderId, o) in _ourOrders.Where(kv => !_restingOrders.ContainsKey(kv.Key)).ToList())
        {
            if (heldTokens.Contains(o.TokenId))
            {
                _ourOrders.Remove(orderId);
                _missingOnce.Remove(orderId);
                continue;
            }

            if (_missingOnce.Add(orderId)) continue;

            _ourOrders.Remove(orderId);
            _missingOnce.Remove(orderId);

            if (!_opt.ReArmGames.Contains(o.Game)) continue;
            if (_placed.Remove(Key(o.TokenId, o.Level))) rearmed++;
        }

        if (rearmed > 0)
            log.LogInformation(
                "Re-armed {Rearmed} levels the exchange cancelled without filling; {Games} may be entered again",
                rearmed, string.Join(", ", _opt.ReArmGames));

        return rearmed;
    }

    /// <summary>Cancels anything resting on a token no longer in the eligible market set.</summary>
    private async Task CancelOrdersOnFinishedMarketsAsync(CancellationToken ct)
    {
        if (_restingOrders.Count == 0 || _opt.DryRun) return;

        var live = _markets.SelectMany(m => m.TokenIds).ToHashSet();
        var stale = _restingOrders.Where(kv => !live.Contains(kv.Value)).Select(kv => kv.Key).ToList();
        if (stale.Count == 0) return;

        var cancelled = await clob.CancelOrdersAsync(stale, ct);
        if (cancelled > 0)
        {
            // Dropped from _ourOrders too, so our own cancel is never re-armed.
            foreach (var id in stale)
            {
                _restingOrders.Remove(id);
                _ourOrders.Remove(id);
                _missingOnce.Remove(id);
            }
            log.LogInformation("Cancelled {Count} orders left on matches that are over", cancelled);
        }
    }

    private void RollDailyBudget()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today == _spendDay) return;

        log.LogInformation("New UTC day; ${Committed} was committed on {Day}", _committedToday, _spendDay);
        _spendDay = today;
        _committedToday = 0m;
    }

    private static string Key(string tokenId, decimal level) =>
        tokenId + "|" + level.ToString("0.###", CultureInfo.InvariantCulture);
}
