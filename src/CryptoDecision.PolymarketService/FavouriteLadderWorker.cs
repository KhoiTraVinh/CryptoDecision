using CryptoDecision.PolymarketService.Polymarket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// Buys the series favourite on a game-market collapse. Per BO3/BO5 in <see cref="PolymarketOptions.LadderGames"/>,
/// the favourite is the team the SERIES market priced at or above <see cref="PolymarketOptions.LadderMinSeriesPrice"/>
/// just before the start; it stays the favourite for the whole series. In each game-winner market
/// the bot rests buys on that team at every rung of <see cref="PolymarketOptions.LadderRungs"/> and
/// holds to resolution. Measured 12-21 on 60 days of Dota 2 fills (README of this service).
/// Runs beside <see cref="EsportsEntryWorker"/>, which leaves orders at rung prices alone.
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

    /// <summary>USD resting in ladder bids, from the last sync plus what was placed since.</summary>
    private decimal _openCost;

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

    private readonly Dictionary<string, (bool Ok, DateTimeOffset At)> _approval = new(StringComparer.OrdinalIgnoreCase);

    private bool Live => !_opt.LadderDryRun;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_opt.LadderGames.Count == 0)
        {
            log.LogInformation("Favourite ladder off (Polymarket__LadderGamesCsv is empty)");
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
            _series = await gamma.FetchSeriesAsync(_opt.LadderGames, _opt.LadderMaxSeriesHours, ct);
            _seriesAt = now;
        }

        // Live: rebuild what is resting or bought from the exchange first; a failed read places nothing.
        if (Live && now - _syncedAt > TimeSpan.FromSeconds(_opt.PositionRefreshSeconds))
        {
            if (!await SyncAsync(ct)) return;
            _syncedAt = now;
            await TakeProfitsAsync(ct);
        }

        var todo = new List<(EsportsSeries Series, SeriesGame Game, string Team, decimal SeriesPrice, string Token)>();
        var favourites = 0;

        foreach (var s in _series)
        {
            var fav = await FavouriteAsync(s, ct);
            if (fav is not { } f) continue;
            favourites++;

            // Only games under way: an order resting at the start is cancelled by the exchange.
            foreach (var g in s.Games.Where(g => g.Open && now >= g.Start + AfterStart))
            {
                var i = g.Outcomes.ToList().FindIndex(o => string.Equals(o, f.Team, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                if (_opt.LadderRungs.Any(r => !_done.Contains(Key(g.TokenIds[i], r.Price))))
                    todo.Add((s, g, f.Team, f.Price, g.TokenIds[i]));
            }
        }

        if (todo.Count > 0)
        {
            var books = await clob.GetBooksAsync(todo.Select(t => t.Token).Distinct().ToList(), ct);
            foreach (var (s, g, team, seriesPrice, token) in todo)
            {
                var ask = books.TryGetValue(token, out var b) ? b.BestAsk : null;
                foreach (var (price, shares) in _opt.LadderRungs)
                {
                    if (_done.Contains(Key(token, price))) continue;

                    var cost = price * shares;
                    if (Live && _opt.LadderMaxOpenUsd > 0 && _openCost + cost > _opt.LadderMaxOpenUsd)
                    {
                        log.LogWarning("Ladder resting cap ${Cap} reached (${Open:0.00} resting); {Question} waits", _opt.LadderMaxOpenUsd, _openCost, g.Question);
                        return;
                    }

                    var crosses = ask is { } a && a <= price ? $" (crosses: ask {a})" : "";
                    if (!Live)
                    {
                        log.LogInformation(
                            "LADDER WOULD REST {Shares} x {Team} @ {Price}{Crosses} (${Cost:0.00}) | series {SeriesPrice:P0} | {Game} | {Question}",
                            shares, team, price, crosses, cost, seriesPrice, s.Game, g.Question);
                    }
                    else
                    {
                        var r = await clob.PlaceRestingBuyAsync(token, price, shares, g.NegRisk, ct);
                        if (!r.Ok)
                        {
                            log.LogWarning("Ladder order rejected for {Team} @ {Price} on {Question}: {Error}", team, price, g.Question, r.Error);
                            continue;
                        }
                        log.LogInformation(
                            "LADDER RESTING {Shares} x {Team} @ {Price}{Crosses} (${Cost:0.00}) | series {SeriesPrice:P0} | {Game} | order {OrderId} | {Question}",
                            shares, team, price, crosses, cost, seriesPrice, s.Game, r.OrderId, g.Question);
                    }

                    _done.Add(Key(token, price));
                    _placedAt[Key(token, price)] = DateTimeOffset.UtcNow;
                    _openCost += cost;
                    _placedToday++;
                }
            }
        }

        if (now - _summaryAt > TimeSpan.FromMinutes(5))
        {
            _summaryAt = now;
            log.LogInformation(
                "Ladder: {Series} series in play, {Favourites} with a favourite >= {Min:P0}, {Placed} rungs {Verb} today, ${Open:0.00} resting",
                _series.Count, favourites, _opt.LadderMinSeriesPrice, _placedToday, Live ? "placed" : "logged", _openCost);
        }
    }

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

        var lo = _opt.LadderRungs.Min(r => r.Price) - 0.005m;
        var hi = _opt.LadderRungs.Max(r => r.Price) + 0.005m;
        var bought = await dataApi.GetBoughtByTokenAsync(address, lo, hi, ct);
        if (bought is null) return false;

        var sold = await dataApi.GetSoldByTokenPriceAsync(address, ct);
        if (sold is null) return false;

        _orders = orders; _bought = bought; _sold = sold;

        var resting = new HashSet<string>();
        var openCost = 0m;
        foreach (var o in orders.Where(o => o.Side == "BUY" && _opt.IsLadderOrderPrice(o.Price)))
        {
            var rung = _opt.LadderRungs.First(r => Math.Abs(r.Price - o.Price) < 0.0005m).Price;
            resting.Add(Key(o.TokenId, rung));
            openCost += Math.Max(0m, o.OriginalSize - o.SizeMatched) * o.Price;
        }

        var filled = new HashSet<string>();
        foreach (var (token, shares) in bought)
        {
            var cum = 0m;
            foreach (var (price, n) in _opt.LadderRungs)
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
        _openCost = openCost;

        log.LogInformation(
            "Ladder sync: {Resting} rungs resting (${Open:0.00}), {Filled} rungs filled, {Pending} missing once, {Vanished} vanished unfilled and will be re-placed if their game is still open",
            resting.Count, openCost, filled.Count, _missingOnce.Count, vanished);
        return true;
    }

    /// <summary>
    /// Rests the take-profit ladder on each favourite token the ladder bought: at every level a sell
    /// of its fraction of the shares BOUGHT (at least 5, the exchange minimum, while that many are
    /// unreserved), the rest held to resolution. A level that has sold anything is final; until
    /// then it is topped up as lower rungs fill, so it covers what is held when the price recovers.
    /// Measured 12-21 (series >= 75%, 20% at 80/85/90/95c): +$334 vs +$369 holding, both halves positive.
    /// </summary>
    private async Task TakeProfitsAsync(CancellationToken ct)
    {
        if (_opt.LadderTakeProfit.Count == 0) return;
        var address = clob.HolderAddress;

        foreach (var s in _series)
        {
            if (!_favourite.TryGetValue(s.SeriesConditionId, out var f) || f.Team is null) continue;
            foreach (var g in s.Games.Where(g => g.Open))
            {
                var i = g.Outcomes.ToList().FindIndex(o => string.Equals(o, f.Team, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                var token = g.TokenIds[i];

                var bought = _bought.GetValueOrDefault(token);
                if (bought < PolymarketOptions.MinOrderShares) continue;

                var soldAt = _sold.GetValueOrDefault(token) ?? [];
                decimal Resting(decimal price) => _orders
                    .Where(o => o.Side == "SELL" && o.TokenId == token && Math.Abs(o.Price - price) < 0.0005m)
                    .Sum(o => Math.Max(0m, o.OriginalSize - o.SizeMatched));

                var unreserved = bought - soldAt.Values.Sum() - _opt.LadderTakeProfit.Sum(t => Resting(t.Price));

                foreach (var (price, fraction) in _opt.LadderTakeProfit)
                {
                    if (soldAt.GetValueOrDefault(Math.Round(price, 2)) > 0m) continue;   // this level has fired

                    var resting = Resting(price);
                    var want = Math.Max(PolymarketOptions.MinOrderShares, Math.Floor(bought * fraction * 100m) / 100m);
                    var shares = Math.Min(want - resting, Math.Floor(unreserved * 100m) / 100m);
                    if (shares < PolymarketOptions.MinOrderShares) continue;

                    if (!await MayMoveAsync(token, g.NegRisk, address, ct)) break;

                    var r = await clob.PlaceRestingSellAsync(token, price, shares, g.NegRisk, ct);
                    if (!r.Ok)
                    {
                        log.LogWarning("Ladder take-profit rejected for {Team} @ {Price} on {Question}: {Error}", f.Team, price, g.Question, r.Error);
                        break;
                    }
                    unreserved -= shares;
                    log.LogInformation("LADDER TAKE-PROFIT SELL {Shares} x {Team} @ {Price} ({Fraction:P0} of {Bought} bought) | order {OrderId} | {Question}",
                        shares, f.Team, price, fraction, bought, r.OrderId, g.Question);
                }
            }
        }
    }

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
