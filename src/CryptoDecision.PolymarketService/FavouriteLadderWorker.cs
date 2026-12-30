using CryptoDecision.PolymarketService.Polymarket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// Buys the series favourite on a game-market collapse. Per BO3/BO5 in <see cref="PolymarketOptions.LadderGames"/>,
/// the favourite is the team the SERIES market priced at or above <see cref="PolymarketOptions.LadderMinSeriesPrice"/>
/// just before the start; it stays the favourite for the whole series. In each game-winner market
/// the bot rests buys on that team at every rung of <see cref="PolymarketOptions.LadderRungs"/> and
/// holds to resolution. Measured 12-21 on 60 days of Dota 2 fills (README of this service).
/// In <see cref="PolymarketOptions.BothSidesGames"/> every other team gets one buy at
/// <see cref="PolymarketOptions.BothSidesPrice"/>, sold whole at <see cref="PolymarketOptions.BothSidesExitPrice"/>;
/// the favourite's own rung at that price already is that buy.
/// Runs beside <see cref="EsportsEntryWorker"/>, which leaves orders at these prices alone.
/// </summary>
public sealed class FavouriteLadderWorker(
    GammaClient gamma,
    ClobClient clob,
    ChainClient chain,
    DataApiClient dataApi,
    IOptions<PolymarketOptions> options,
    ILogger<FavouriteLadderWorker> log) : BackgroundService
{
    private readonly PolymarketOptions _opt = options.Value;

    /// <summary>What to buy and sell on one token.</summary>
    private sealed class Plan
    {
        public required string Name { get; init; }
        public required IReadOnlyList<(decimal Price, decimal Shares)> Rungs { get; init; }
        public required IReadOnlyList<(decimal Price, decimal Fraction)> TakeProfit { get; init; }
        public required decimal MaxOpenUsd { get; init; }

        /// <summary>Never cross: a team already at the price has nothing left to fall through.</summary>
        public bool RestOnly { get; init; }

        /// <summary>USD resting in this plan's bids, from the last sync plus what was placed since.</summary>
        public decimal OpenUsd { get; set; }
    }

    private readonly Plan _ladder = new()
    {
        Name = "LADDER",
        Rungs = options.Value.LadderRungs,
        TakeProfit = options.Value.LadderTakeProfit,
        MaxOpenUsd = options.Value.LadderMaxOpenUsd,
    };

    private readonly Plan _bothSides = new()
    {
        Name = "BOTH SIDES",
        Rungs = [(options.Value.BothSidesPrice, options.Value.BothSidesShares)],
        TakeProfit = [(options.Value.BothSidesExitPrice, 1m)],
        MaxOpenUsd = options.Value.BothSidesMaxOpenUsd,
        RestOnly = true,
    };

    /// <summary>The plan of every token seen, fixed once its series favourite is known.</summary>
    private readonly Dictionary<string, Plan> _plans = [];

    /// <summary>Series condition id to (favourite or null, when it was read).</summary>
    private readonly Dictionary<string, (string? Team, decimal? Price, DateTimeOffset At)> _favourite = [];

    /// <summary>"token|rung" already acted on: resting, filled, or (dry run) logged.</summary>
    private readonly HashSet<string> _done = [];

    private IReadOnlyList<EsportsSeries> _series = [];
    private DateTimeOffset _seriesAt = DateTimeOffset.MinValue;
    private DateTimeOffset _syncedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _summaryAt = DateTimeOffset.MinValue;
    private bool _connected;
    private DateOnly _day = DateOnly.FromDateTime(DateTime.UtcNow);
    private int _placedToday;

    /// <summary>When each "token|rung" was placed: a fresh order gets time to show in the open-order list.</summary>
    private readonly Dictionary<string, DateTimeOffset> _placedAt = [];

    /// <summary>Rungs missing from the book (and not bought) at one sync; gone at the next, they are re-placed.</summary>
    private readonly HashSet<string> _missingOnce = [];

    /// <summary>
    /// Polymarket cancels resting orders on a sports market when its game starts (12-22: every
    /// ladder placed minutes before the start vanished unfilled), so rungs go in only after it.
    /// </summary>
    private static readonly TimeSpan AfterStart = TimeSpan.FromMinutes(2);

    /// <summary>From the last successful sync: open orders, ladder-priced buys and all sells per token.</summary>
    private IReadOnlyList<OpenOrder> _orders = [];
    private Dictionary<string, decimal> _bought = [];
    private Dictionary<string, Dictionary<decimal, decimal>> _sold = [];

    /// <summary>Take-profits placed this run, and those seen neither resting nor sold once: the feeds lag a fill.</summary>
    private readonly HashSet<string> _sellPlaced = [];
    private readonly HashSet<string> _sellMissingOnce = [];

    private readonly Dictionary<string, (bool Ok, DateTimeOffset At)> _approval = new(StringComparer.OrdinalIgnoreCase);

    private bool Live => !_opt.LadderDryRun;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_opt.LadderGames.Count == 0 && _opt.BothSidesGames.Count == 0)
        {
            log.LogInformation("Favourite ladder and both sides off (Polymarket__LadderGamesCsv and BothSidesGamesCsv are empty)");
            return;
        }

        log.LogInformation(
            "Favourite ladder starting. Mode={Mode} Games=[{Games}] Favourite=series >= {Min:P0} before the start " +
            "Rungs=[{Rungs}] (max ${Max:0.00} a game, placed once the game has started) TakeProfit=[{TakeProfit}] MaxResting=${Cap}",
            Live ? "LIVE (real money)" : "DRY RUN (logs only)", string.Join(", ", _opt.LadderGames), _opt.LadderMinSeriesPrice,
            string.Join(", ", _opt.LadderRungs.Select(r => $"{r.Shares}@{r.Price}")),
            _opt.LadderRungs.Sum(r => r.Price * r.Shares),
            _opt.LadderTakeProfit.Count == 0 ? "hold to resolution" : string.Join(", ", _opt.LadderTakeProfit.Select(t => $"{t.Fraction:P0} at {t.Price}")) + ", rest held",
            _opt.LadderMaxOpenUsd);

        if (_opt.BothSidesGames.Count > 0)
            log.LogInformation(
                "Both sides starting. Mode={Mode} Games=[{Games}] {Shares}@{Price} on each team, all sold at {Exit}. MaxResting=${Cap}",
                Live ? "LIVE (real money)" : "DRY RUN (logs only)", string.Join(", ", _opt.BothSidesGames),
                _opt.BothSidesShares, _opt.BothSidesPrice, _opt.BothSidesExitPrice, _opt.BothSidesMaxOpenUsd);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CycleAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never let the ladder take the host (and the 1c bot) down with it.
                log.LogError(ex, "Favourite ladder cycle failed; retrying");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CycleAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (today != _day) { _day = today; _placedToday = 0; }

        if (Live && !_connected)
        {
            await clob.ConnectAsync(ct);
            _connected = true;
        }

        if (now - _seriesAt > TimeSpan.FromSeconds(_opt.MarketRefreshSeconds))
        {
            var games = _opt.LadderGames.Union(_opt.BothSidesGames).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _series = await gamma.FetchSeriesAsync(games, _opt.LadderMaxSeriesHours, ct);
            _seriesAt = now;
        }

        var favourites = await AssignPlansAsync(ct);

        // Live: rebuild what is resting or bought from the exchange first; a failed read places nothing.
        if (Live && now - _syncedAt > TimeSpan.FromSeconds(_opt.PositionRefreshSeconds))
        {
            if (!await SyncAsync(ct)) return;
            _syncedAt = now;
            await TakeProfitsAsync(ct);
        }

        // Only games under way: an order resting at the start is cancelled by the exchange.
        var todo = PlannedTokens()
            .Where(t => now >= t.Game.Start + AfterStart && t.Plan.Rungs.Any(r => !_done.Contains(Key(t.Token, r.Price))))
            .ToList();

        if (todo.Count > 0)
        {
            var books = await clob.GetBooksAsync(todo.Select(t => t.Token).Distinct().ToList(), ct);
            var capped = new HashSet<Plan>();
            foreach (var (s, g, team, token, plan) in todo)
            {
                var ask = books.TryGetValue(token, out var b) ? b.BestAsk : null;
                var seriesPrice = _favourite.TryGetValue(s.SeriesConditionId, out var f) ? f.Price : null;
                foreach (var (price, shares) in plan.Rungs)
                {
                    if (capped.Contains(plan)) break;
                    if (_done.Contains(Key(token, price))) continue;
                    if (plan.RestOnly && (ask is null || ask.Value <= price)) continue;

                    var cost = price * shares;
                    if (Live && plan.MaxOpenUsd > 0 && plan.OpenUsd + cost > plan.MaxOpenUsd)
                    {
                        log.LogWarning("{Plan} resting cap ${Cap} reached (${Open:0.00} resting); {Question} waits", plan.Name, plan.MaxOpenUsd, plan.OpenUsd, g.Question);
                        capped.Add(plan);
                        break;
                    }

                    var crosses = ask is { } a && a <= price ? $" (crosses: ask {a})" : "";
                    if (!Live)
                    {
                        log.LogInformation(
                            "{Plan} WOULD REST {Shares} x {Team} @ {Price}{Crosses} (${Cost:0.00}) | series favourite {SeriesPrice:P0} | {Game} | {Question}",
                            plan.Name, shares, team, price, crosses, cost, seriesPrice, s.Game, g.Question);
                    }
                    else
                    {
                        var r = await clob.PlaceRestingBuyAsync(token, price, shares, g.NegRisk, ct);
                        if (!r.Ok)
                        {
                            log.LogWarning("{Plan} order rejected for {Team} @ {Price} on {Question}: {Error}", plan.Name, team, price, g.Question, r.Error);
                            continue;
                        }
                        log.LogInformation(
                            "{Plan} RESTING {Shares} x {Team} @ {Price}{Crosses} (${Cost:0.00}) | series favourite {SeriesPrice:P0} | {Game} | order {OrderId} | {Question}",
                            plan.Name, shares, team, price, crosses, cost, seriesPrice, s.Game, r.OrderId, g.Question);
                    }

                    _done.Add(Key(token, price));
                    _placedAt[Key(token, price)] = DateTimeOffset.UtcNow;
                    plan.OpenUsd += cost;
                    _placedToday++;
                }
            }
        }

        if (now - _summaryAt > TimeSpan.FromMinutes(5))
        {
            _summaryAt = now;
            log.LogInformation(
                "Ladder: {Series} series in play, {Favourites} with a favourite >= {Min:P0}, {Placed} rungs {Verb} today, ${Open:0.00} resting, both sides ${BothSides:0.00}",
                _series.Count, favourites, _opt.LadderMinSeriesPrice, _placedToday, Live ? "placed" : "logged", _ladder.OpenUsd, _bothSides.OpenUsd);
        }
    }

    /// <summary>
    /// Gives each team of each game its plan and returns how many series have a favourite. A series
    /// whose favourite cannot be read yet waits, so the favourite never gets the wrong plan.
    /// </summary>
    private async Task<int> AssignPlansAsync(CancellationToken ct)
    {
        var favourites = 0;
        foreach (var s in _series)
        {
            string? favourite = null;
            if (_opt.LadderGames.Contains(s.Game))
            {
                favourite = (await FavouriteAsync(s, ct))?.Team;
                if (favourite is not null) favourites++;
                else if (_favourite[s.SeriesConditionId].Price is null) continue;
            }

            foreach (var g in s.Games)
                for (var i = 0; i < g.TokenIds.Count; i++)
                    if (string.Equals(g.Outcomes[i], favourite, StringComparison.OrdinalIgnoreCase))
                        _plans.TryAdd(g.TokenIds[i], _ladder);
                    else if (_opt.BothSidesGames.Contains(s.Game))
                        _plans.TryAdd(g.TokenIds[i], _bothSides);
        }
        return favourites;
    }

    /// <summary>Every token with a plan in a game still open, the ladder's first.</summary>
    private IEnumerable<(EsportsSeries Series, SeriesGame Game, string Team, string Token, Plan Plan)> PlannedTokens() =>
        from s in _series
        from g in s.Games
        where g.Open
        from i in Enumerable.Range(0, g.TokenIds.Count)
        where _plans.ContainsKey(g.TokenIds[i])
        let plan = _plans[g.TokenIds[i]]
        orderby plan == _ladder ? 0 : 1
        select (s, g, g.Outcomes[i], g.TokenIds[i], plan);

    /// <summary>The series favourite, read once from the series tape just before the start.</summary>
    private async Task<(string Team, decimal Price)?> FavouriteAsync(EsportsSeries s, CancellationToken ct)
    {
        if (_favourite.TryGetValue(s.SeriesConditionId, out var c))
        {
            // A failed read is retried after ten minutes; a decided one is final.
            if (c.Price is not null || DateTimeOffset.UtcNow - c.At < TimeSpan.FromMinutes(10))
                return c.Team is { } t ? (t, c.Price!.Value) : null;
        }

        var p0 = await dataApi.GetPriceBeforeAsync(s.SeriesConditionId, s.Teams[0], s.Start, ct);
        if (p0 is null)
        {
            _favourite[s.SeriesConditionId] = (null, null, DateTimeOffset.UtcNow);
            return null;
        }

        var (team, price) = p0.Value >= 0.5m ? (s.Teams[0], p0.Value) : (s.Teams[1], 1m - p0.Value);
        var isFav = price >= _opt.LadderMinSeriesPrice;
        _favourite[s.SeriesConditionId] = (isFav ? team : null, price, DateTimeOffset.UtcNow);

        log.LogInformation("Ladder series {Title}: {Team} {Price:P0} before the start -> {Verdict}",
            s.Title, team, price, isFav ? "favourite, laddering its games" : $"under {_opt.LadderMinSeriesPrice:P0}, skipped");
        return isFav ? (team, price) : null;
    }

    /// <summary>
    /// Rebuilds the rungs from the exchange: resting (open orders at rung prices) or bought
    /// (activity, filled top rung first, the order a falling price fills them in). A rung we placed
    /// that is neither, on two syncs running and over ten minutes after placing, vanished without a
    /// fill (cancelled by the exchange) and is re-placed. False when any read failed: then nothing
    /// is placed or released, so a failed read can never cause a duplicate.
    /// </summary>
    private async Task<bool> SyncAsync(CancellationToken ct)
    {
        var address = clob.HolderAddress;
        if (string.IsNullOrWhiteSpace(address)) return false;

        IReadOnlyList<OpenOrder> orders;
        try { orders = await clob.GetOpenOrdersAsync(strict: true, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Ladder open-order read failed; placing nothing until it works");
            return false;
        }

        var prices = (_opt.LadderGames.Count > 0 ? _ladder.Rungs : [])
            .Concat(_opt.BothSidesGames.Count > 0 ? _bothSides.Rungs : [])
            .Select(r => r.Price).ToList();
        var lo = prices.Min() - 0.005m;
        var hi = prices.Max() + 0.005m;
        var bought = await dataApi.GetBoughtByTokenAsync(address, lo, hi, ct);
        if (bought is null) return false;

        var sold = await dataApi.GetSoldByTokenPriceAsync(address, ct);
        if (sold is null) return false;

        _orders = orders; _bought = bought; _sold = sold;

        var resting = new HashSet<string>();
        _ladder.OpenUsd = _bothSides.OpenUsd = 0m;
        foreach (var o in orders.Where(o => o.Side == "BUY" && _opt.IsLadderOrderPrice(o.Price)))
        {
            resting.Add(Key(o.TokenId, o.Price));
            PlanOf(o.TokenId).OpenUsd += Math.Max(0m, o.OriginalSize - o.SizeMatched) * o.Price;
        }

        var filled = new HashSet<string>();
        foreach (var (token, shares) in bought)
        {
            var cum = 0m;
            foreach (var (price, n) in PlanOf(token).Rungs)
            {
                cum += n;
                if (cum <= shares + 0.5m) filled.Add(Key(token, price));
            }
        }

        var vanished = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _done.ToList())
        {
            if (resting.Contains(key) || filled.Contains(key)) { _missingOnce.Remove(key); continue; }
            if (_placedAt.TryGetValue(key, out var at) && now - at < TimeSpan.FromMinutes(10)) continue;
            if (_missingOnce.Add(key)) continue;

            _missingOnce.Remove(key);
            _done.Remove(key);
            _placedAt.Remove(key);
            vanished++;
        }

        _done.UnionWith(resting);
        _done.UnionWith(filled);

        log.LogInformation(
            "Ladder sync: {Resting} rungs resting (${Open:0.00}, both sides ${BothSides:0.00}), {Filled} rungs filled, {Pending} missing once, {Vanished} vanished unfilled and will be re-placed if their game is still open",
            resting.Count, _ladder.OpenUsd, _bothSides.OpenUsd, filled.Count, _missingOnce.Count, vanished);
        return true;
    }

    /// <summary>
    /// Rests each token's take-profits once it bought: at every level a sell
    /// of its fraction of the shares BOUGHT (at least 5, the exchange minimum, while that many are
    /// unreserved), the rest held to resolution. A level that has sold anything is final; until
    /// then it is topped up as lower rungs fill, so it covers what is held when the price recovers.
    /// Measured 12-21 (series >= 75%, 20% at 80/85/90/95c): +$334 vs +$369 holding, both halves positive.
    /// </summary>
    private async Task TakeProfitsAsync(CancellationToken ct)
    {
        var address = clob.HolderAddress;

        foreach (var (_, g, team, token, plan) in PlannedTokens())
        {
            var bought = _bought.GetValueOrDefault(token);
            if (bought < PolymarketOptions.MinOrderShares) continue;

            var soldAt = _sold.GetValueOrDefault(token) ?? [];
            decimal Resting(decimal price) => _orders
                .Where(o => o.Side == "SELL" && o.TokenId == token && Math.Abs(o.Price - price) < 0.0005m)
                .Sum(o => Math.Max(0m, o.OriginalSize - o.SizeMatched));

            // On a both-sides token the 1c entries sell their own shares too; those are not ours.
            var sold = soldAt.Where(kv => plan == _ladder || !_opt.IsOneCentSalePrice(kv.Key)).Sum(kv => kv.Value);
            var unreserved = bought - sold - plan.TakeProfit.Sum(t => Resting(t.Price));

            foreach (var (price, fraction) in plan.TakeProfit)
            {
                if (soldAt.GetValueOrDefault(Math.Round(price, 2)) > 0m) continue;   // this level has fired

                var resting = Resting(price);
                var want = Math.Max(PolymarketOptions.MinOrderShares, Math.Floor(bought * fraction * 100m) / 100m);
                var shares = Math.Min(want - resting, Math.Floor(unreserved * 100m) / 100m);
                if (shares < PolymarketOptions.MinOrderShares) continue;

                // Gone from the book but not yet shown as sold: give the feed one more sync.
                if (resting > 0m) _sellMissingOnce.Remove(Key(token, price));
                else if (_sellPlaced.Contains(Key(token, price)) && _sellMissingOnce.Add(Key(token, price))) continue;

                if (!await MayMoveAsync(token, g.NegRisk, address, ct)) break;

                var r = await clob.PlaceRestingSellAsync(token, price, shares, g.NegRisk, ct);
                if (!r.Ok)
                {
                    log.LogWarning("{Plan} take-profit rejected for {Team} @ {Price} on {Question}: {Error}", plan.Name, team, price, g.Question, r.Error);
                    break;
                }
                unreserved -= shares;
                _sellPlaced.Add(Key(token, price));
                _sellMissingOnce.Remove(Key(token, price));
                log.LogInformation("{Plan} TAKE-PROFIT SELL {Shares} x {Team} @ {Price} ({Fraction:P0} of {Bought} bought) | order {OrderId} | {Question}",
                    plan.Name, shares, team, price, fraction, bought, r.OrderId, g.Question);
            }
        }
    }

    /// <summary>A token's plan; one not seen in the scan since the start counts as the ladder's.</summary>
    private Plan PlanOf(string token) => _plans.GetValueOrDefault(token) ?? _ladder;

    /// <summary>Whether the exchange may move our outcome tokens (a sell needs it, a buy never does); cached ten minutes.</summary>
    private async Task<bool> MayMoveAsync(string token, bool negRisk, string owner, CancellationToken ct)
    {
        var contract = clob.OutcomeTokenContractFor(token);
        var exchange = clob.ExchangeAddressFor(token, negRisk);
        var key = contract + "|" + exchange;
        if (_approval.TryGetValue(key, out var c) && DateTimeOffset.UtcNow - c.At < TimeSpan.FromMinutes(10)) return c.Ok;

        var ok = await chain.IsApprovedForAllAsync(contract, owner, exchange, ct);
        if (ok is null) return false;
        _approval[key] = (ok.Value, DateTimeOffset.UtcNow);
        if (!ok.Value)
            log.LogWarning("Ladder take-profit skipped: exchange {Exchange} is not approved on {Contract}. One manual sell of such a position on polymarket.com grants it",
                exchange, contract);
        return ok.Value;
    }

    private static string Key(string token, decimal price) => $"{token}|{price:0.###}";
}
