using CryptoDecision.PolymarketService.Polymarket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// The whole strategy: on an esports match market with real volume, leave a resting buy at
/// 1c on whichever side is collapsing, and wait. If that side keeps losing, the price falls
/// through the order and fills it; otherwise it expires when the market resolves. When the
/// match swings and the other side collapses too, rest on that one as well — holding both
/// tokens at 1c guarantees owning the winner. There is no exit leg.
///
/// Resting orders, not market buys: the price usually gaps straight through the entry band,
/// so a taker would rarely fill at 1c and would mostly buy sides that are already dead.
/// </summary>
public sealed partial class EsportsEntryWorker(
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

    /// <summary>
    /// Every order this process placed, with its level and game, kept until accounted for.
    /// Only this map can later tell a fill from a cancel.
    /// </summary>
    private readonly Dictionary<string, (string TokenId, decimal Level, string Game)> _ourOrders = [];

    /// <summary>
    /// Orders absent from the book on one sync. A fill reaches the book before the position
    /// feed, so an order must be missing on two consecutive syncs before it counts as cancelled.
    /// </summary>
    private readonly HashSet<string> _missingOnce = [];

    /// <summary>Sides seen under the arming floor this cycle; reset per cycle, read by the cycle log.</summary>
    private int _skippedBelowBand;

    private IReadOnlyList<EsportsMarket> _markets = [];
    private DateTimeOffset _marketsAt = DateTimeOffset.MinValue;
    private DateTimeOffset _syncedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCycleLog = DateTimeOffset.MinValue;

    /// <summary>Orders actually sent to the exchange this run.</summary>
    private int _ordersSent;

    private DateOnly _spendDay = DateOnly.FromDateTime(DateTime.UtcNow);
    private decimal _committedToday;

    /// <summary>Polymarket rejects orders under 5 shares.</summary>
    private const decimal MinOrderShares = 5m;

    /// <summary>When a take-profit sell for a token was last REJECTED; retried after two minutes, not every sync.</summary>
    private readonly Dictionary<string, DateTimeOffset> _takeProfitAt = [];

    /// <summary>
    /// Shares this process has put up for sale, per token and rung price. The guard against
    /// selling a rung twice: once a rung fills, its order leaves the book immediately, but the
    /// activity feed and the position feed can take a while to show the sale. Without this
    /// ledger that gap reads as "rung not placed" and the rung is sold again out of the
    /// share that was meant to ride to resolution.
    /// </summary>
    private readonly Dictionary<string, Dictionary<decimal, decimal>> _takeProfitPlaced = [];

    /// <summary>Per exchange: may it move our outcome tokens, and when that was last read.</summary>
    private readonly Dictionary<string, (bool Approved, DateTimeOffset At)> _approvals = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset _approvalWarnedAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Also fills the array defaults; see the binding note on PolymarketOptions.
        _opt.Validate();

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

        if (_opt.PairGames.Count > 0)
            log.LogInformation("Both-sides TEST on [{Games}]: {Shares} shares a leg at one of [{Levels}] per market",
                string.Join(", ", _opt.PairGames), _opt.PairShares, string.Join(", ", _opt.PairLevels));

        // Throws rather than returning: a BackgroundService that returns leaves the
        // container "Up" with a dead bot. Throwing stops the host and the restart policy
        // retries, so a real misconfiguration crash-loops loudly.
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

    /// <summary>
    /// Proves the wallet before the first order. Skipped in dry-run with no key configured,
    /// so the scanner can be watched on its own.
    /// </summary>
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

        // The CLOB figure is the legacy USDC.e view and reads zero for a pUSD-funded account;
        // the on-chain figure, read against the exchange this bot signs for, is the gate.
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

        // For signature types 1 and 2 the funds live in a proxy, never the wallet address
        // itself, so equal addresses mean FunderAddress was set to the wallet by mistake.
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
            // Orders would be accepted and never settle. Approvals need an on-chain
            // transaction, which one manual trade on polymarket.com performs.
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

        await RunPairsAsync(ct);

        // Only markets with at least one unplaced level can produce an order.
        var open = _markets.Where(HasWorkLeft).ToList();
        if (open.Count == 0) return;

        var books = await clob.GetBooksAsync(open.SelectMany(m => m.TokenIds).Distinct().ToList(), ct);
        var placed = 0;
        var armed = 0;
        var nearest = 1m;
        var nearestOn = "";

        // Why an armed side produced no order, so a waiting bot can be told from a broken one.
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

                    // The order must rest, not cross: an ask at or below the level would fill
                    // immediately as a taker, buying an already-collapsed side.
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

    /// <summary>
    /// Whether a market still has a side we could act on. A committed market's other side is
    /// excluded when RestBothSides is off, so its book is not fetched for nothing.
    /// </summary>
    private bool HasWorkLeft(EsportsMarket m)
    {
        var candidates = !_opt.RestBothSides && _committedSide.TryGetValue(m.ConditionId, out var side)
            ? m.TokenIds.Where(t => t == side)
            : m.TokenIds;

        return candidates.Any(t => _opt.EntryPrices.Any(l => !_placed.Contains(Key(t, l))));
    }

    /// <summary>
    /// Which side of the match to arm, if any: a side whose ask sits inside the arming band
    /// (<see cref="PolymarketOptions.ArmFloorFor"/> to <see cref="PolymarketOptions.ArmFor"/>).
    /// The collapsing side selects itself. Two sides cannot be in the band at once, so at
    /// most one new side arms per cycle.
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

        // Below the floor usually means the map is already over. Counted for the cycle log.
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
        if (_placed.Contains(Key(tokenId, level))) return false;

        // Read per order: the overnight schedule changes it under a long-running process.
        // Whole shares, rounded down, so the stake is a ceiling.
        var stake = _opt.StakeFor(DateTimeOffset.UtcNow, market.Game);

        var shares = Math.Floor(stake / level);
        if (shares < MinOrderShares)
        {
            log.LogWarning("Stake ${Stake} at {Level} is only {Shares} whole shares, under Polymarket's {Min}-share minimum; skipping",
                stake, level, shares, MinOrderShares);
            return false;
        }

        // Budget against what the order actually costs, not the nominal stake.
        var notional = shares * level;

        // With the cap at 0 the account balance is the only daily limit.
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

    /// <summary>
    /// Records a placement and pins the market to this side. The pin is only read when
    /// <see cref="PolymarketOptions.RestBothSides"/> is off.
    /// </summary>
    private void Commit(EsportsMarket market, string tokenId, decimal level, string? orderId)
    {
        _placed.Add(Key(tokenId, level));
        _committedSide[market.ConditionId] = tokenId;
        if (!string.IsNullOrEmpty(orderId))
        {
            _restingOrders[orderId] = tokenId;

            // Game captured now: the market may have left the scan by the time the order is
            // found missing.
            _ourOrders[orderId] = (tokenId, level, market.Game);
        }
    }

    /// <summary>
    /// Rebuilds holdings and resting orders from the exchange. This is the whole
    /// duplicate-entry defence and why the service needs no database: positions are on-chain
    /// and open orders live on the CLOB, so both survive a restart.
    /// </summary>
    private async Task SyncWithExchangeAsync(CancellationToken ct)
    {
        var address = clob.HolderAddress;
        if (string.IsNullOrWhiteSpace(address)) return;

        var ok = true;
        var ordersRead = false;
        var sells = new List<OpenOrder>();
        var positions = new List<ExchangePosition>();

        // ORDER MATTERS: book first, positions second, so the position snapshot is newer. A
        // fill between the two reads then appears as a held position, not as a cancel.
        try
        {
            var orders = await clob.GetOpenOrdersAsync(ct);
            _restingOrders.Clear();

            foreach (var o in orders)
            {
                // A resting take-profit. Tracked apart from the buys so nothing that manages
                // entries - re-arm, the finished-market cancel - ever touches it.
                if (o.Side == "SELL") { sells.Add(o); continue; }
                if (o.Side != "BUY") continue;
                _restingOrders[o.Id] = o.TokenId;
                if (IsPairOrder(o)) _pairOrderTokens.Add(o.TokenId);
                _placed.Add(Key(o.TokenId, o.Price));

                // Still on the book, so not missing: keeps "two consecutive syncs" honest.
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
                // A both-sides test leg: remembered so the market is never paired twice, and
                // otherwise invisible here - it must not block a 1c entry on that token, count
                // as a fill of a 1c order, or get a take-profit ladder. Held to resolution.
                if (_opt.IsPairLeg(p.AvgPrice))
                {
                    _pairConditions.Add(p.ConditionId);
                    continue;
                }

                _committedSide[p.ConditionId] = p.TokenId;
                held.Add(p.TokenId);
                positions.Add(p);

                // Block every level on a held token: a position does not say which level
                // bought it, and re-buying after a restart is the worse failure.
                foreach (var level in _opt.EntryPrices) _placed.Add(Key(p.TokenId, level));
            }
        }
        catch (Exception ex)
        {
            // Keep what we know: a failed read must never look like "I hold nothing".
            log.LogWarning(ex, "Position sync failed; keeping the previous picture");
            heldIsComplete = false;
            ok = false;
        }

        // Re-arming needs both reads; half a picture risks a double buy.
        var rearmed = ordersRead && heldIsComplete ? ReleaseVanishedOrders(held) : 0;

        // Same rule as re-arming: a sell decided on half a picture can sell twice.
        var takeProfits = ordersRead && heldIsComplete ? await PlaceTakeProfitsAsync(address, positions, sells, ct) : 0;

        log.LogInformation(
            "Exchange sync: {Resting} resting orders, {Markets} markets blocked from re-entry, {Rearmed} re-armed, {Pending} awaiting a second look, {TakeProfitResting} take-profit tokens resting, {TakeProfitPlaced} take-profit sells placed",
            _restingOrders.Count, _committedSide.Count, rearmed, _missingOnce.Count, sells.Select(o => o.TokenId).Distinct().Count(), takeProfits);

        // Only advance the clock on a clean sync, so a failure retries next cycle.
        if (ok) _syncedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Re-opens the entry level for orders the exchange cancelled, so a token is not locked out
    /// for the life of the process. Guards:
    ///
    ///   holding the token  - a fill leaves a position; so does a partial fill, which keeps
    ///                        the level locked. Buying one side twice is the worse error.
    ///   two syncs missing  - the position feed lags the book by seconds.
    ///   game on the list   - see PolymarketOptions.ReArmGamesCsv.
    ///
    /// Orders we cancel ourselves are dropped from the map when the cancel is issued.
    /// </summary>
    /// <summary>
    /// Keeps every held position in a take-profit game covered by its ladder, as soon as
    /// there are shares to cover - not after the buy has finished filling. A buy that fills
    /// in part and then sits at 1c while the price recovers is exactly the comeback the
    /// ladder exists for, and waiting for the rest of that buy meant never placing it.
    ///
    /// Each rung's target is its fraction of the ORIGINAL position (held now plus sold so
    /// far), and only the shortfall is placed - so later buy fills are topped up, and a
    /// rung that has filled is never sold again. Three guards, each against selling more
    /// than intended:
    ///
    ///   ledger     - shares this process already put up per rung. A filled rung leaves
    ///                the book at once but the feeds that show the sale lag behind it;
    ///                without the ledger that gap reads as "rung missing" and sells it twice.
    ///   exchange   - resting sells at the rung plus sales attributed to it (cheapest rung
    ///                first, the order they fill in), so a restart starts from the truth.
    ///   ceiling    - never more than held minus everything already resting for sale,
    ///                manual orders included.
    ///
    /// Unreadable sale history skips the pass entirely: unknown must never mean "unsold".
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

            // Game and neg-risk come from the live scan. A market no longer in it is over,
            // and there is nothing left to sell into.
            var market = _markets.FirstOrDefault(m => m.TokenIds.Contains(p.TokenId));
            if (market is null || !_opt.TakeProfitGames.Contains(market.Game)) continue;

            candidates.Add((p, market));
        }

        if (candidates.Count == 0) return 0;

        var totals = await dataApi.GetTradeTotalsAsync(address, _opt.PairFloor, ct);
        if (totals is null) return 0;
        var (sold, pairBought) = totals.Value;

        static decimal Floor2(decimal v) => Math.Floor(v * 100m) / 100m;
        static decimal Remaining(OpenOrder o) => Math.Max(0m, o.OriginalSize - o.SizeMatched);

        var placed = 0;

        foreach (var (p, market) in candidates)
        {
            var tokenSells = sells.Where(o => o.TokenId == p.TokenId).ToList();
            var soldShares = sold.GetValueOrDefault(p.TokenId);
            // Shares a both-sides leg added to this token are held to resolution: they are
            // neither part of the ladder's base nor available to it.
            var own = p.Size - pairBought.GetValueOrDefault(p.TokenId);
            if (own < MinOrderShares) continue;

            var original = own + soldShares;
            var available = Floor2(own - tokenSells.Sum(Remaining));
            var ledger = _takeProfitPlaced.TryGetValue(p.TokenId, out var l) ? l : _takeProfitPlaced[p.TokenId] = [];

            // Work out every rung's shortfall first, so nothing is sent for a position that
            // turns out to be fully covered - and the approval read is only paid when needed.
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
                if (need >= MinOrderShares) plan.Add((price, fraction, need, covered));
            }

            if (plan.Count == 0 || available < MinOrderShares) continue;

            var exchange = clob.ExchangeAddressFor(p.TokenId, market.NegRisk);
            if (!await ExchangeMayMoveOutcomeTokensAsync(clob.OutcomeTokenContractFor(p.TokenId), exchange, address, ct)) continue;

            var index = market.TokenIds.ToList().IndexOf(p.TokenId);
            var outcome = index >= 0 && index < market.Outcomes.Count ? market.Outcomes[index] : p.Outcome;

            foreach (var (price, fraction, need, covered) in plan)
            {
                var shares = Math.Min(need, available);
                if (shares < MinOrderShares) break;

                var result = await clob.PlaceRestingSellAsync(p.TokenId, price, shares, market.NegRisk, ct);
                if (result.Ok)
                {
                    placed++;
                    available -= shares;
                    ledger[price] = covered + shares;
                    log.LogInformation(
                        "TAKE-PROFIT SELL {Shares} x {Outcome} @ {Price} (rung {Fraction:P0} of {Original} original, {Held} held) | {Game} | order {OrderId} | {Question}",
                        shares, outcome, price, fraction, original, p.Size, market.Game, result.OrderId, market.Question);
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
    /// Whether the exchange may transfer this wallet's outcome tokens - the permission a
    /// sell needs and a buy does not. Read on-chain and cached for ten minutes, so granting
    /// it takes effect without a restart.
    ///
    /// The approval lives on the contract that HOLDS the token, and v1 and v2 tokens live
    /// on different contracts (see PolymarketOptions.V2ConditionalTokensAddress). The first
    /// build asked the classic contract about v2 tokens and read "not approved" for an
    /// exchange that had been approved all along, so it would never have sold a single
    /// Dota 2 position placed after 2026-12-03.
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

            // First time missing: wait one more sync before believing it.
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
            // Also dropped from _ourOrders, so our own cancel is never re-armed as if the
            // exchange had made it.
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
        tokenId + "|" + level.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
}
