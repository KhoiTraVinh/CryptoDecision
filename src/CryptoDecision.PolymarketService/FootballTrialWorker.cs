using System.Globalization;
using CryptoDecision.PolymarketService.Polymarket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// Paper trial, logs only: in every match of <see cref="PolymarketOptions.FootballTag"/>, buys
/// <see cref="PolymarketOptions.FootballStakeUsd"/> of the weaker team five minutes before the
/// kick-off when it costs <see cref="PolymarketOptions.FootballMaxPrice"/> or less, and holds it to
/// the result. Nothing is bought once a match has started. It has no <see cref="ClobClient"/>, so
/// it cannot send an order. Every start replays all matches since
/// <see cref="PolymarketOptions.FootballSince"/>, so the totals survive a restart without a database.
/// </summary>
public sealed class FootballTrialWorker(
    GammaClient gamma,
    DataApiClient dataApi,
    IOptions<PolymarketOptions> options,
    ILogger<FootballTrialWorker> log) : BackgroundService
{
    private static readonly TimeSpan BeforeStart = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    /// <summary>Upper edges of the price groups reported apart from the total.</summary>
    private static readonly decimal[] Bands = [0.03m, 0.05m, 0.10m, 0.15m, 1m];

    private readonly PolymarketOptions _opt = options.Value;

    /// <summary>Decision per match, kept once made; a null buy means the weaker team cost too much.</summary>
    private readonly Dictionary<string, Buy?> _decided = [];

    private readonly Dictionary<string, (Buy Buy, bool Won, decimal Pnl)> _results = [];

    private bool _replayed;

    private sealed record Buy(FootballTeam Team, decimal Price, decimal Shares, decimal Cost);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_opt.FootballTag))
        {
            log.LogInformation("Football trial off (Polymarket__FootballTag is empty)");
            return;
        }

        log.LogInformation(
            "Football trial starting. LOGS ONLY, never orders. Tag={Tag} ${Stake} on the weaker team before the kick-off at {Max} or less, matches since {Since}",
            _opt.FootballTag, _opt.FootballStakeUsd, _opt.FootballMaxPrice, Since);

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
                // A paper trial must never take the live bots down with it.
                log.LogWarning(ex, "Football trial cycle failed; retrying");
            }

            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private string Since => _opt.FootballSince.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task CycleAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var from = _opt.FootballSince;
        if (_replayed && now.AddDays(-4) > from) from = now.AddDays(-4);

        var before = _results.Count;
        foreach (var m in await gamma.FetchFootballAsync(_opt.FootballTag, from, now + BeforeStart, ct))
        {
            if (!_decided.ContainsKey(m.Id) && !await DecideAsync(m, ct)) continue;
            if (_decided[m.Id] is { } buy && m.Resolved && !_results.ContainsKey(m.Id)) RecordResult(m, buy);
        }

        if (!_replayed || _results.Count > before) LogTotals();
        _replayed = true;
    }

    /// <summary>False until both teams' prices five minutes before the start can be read.</summary>
    private async Task<bool> DecideAsync(FootballMatch m, CancellationToken ct)
    {
        var at = m.Start - BeforeStart;
        if (await dataApi.GetPriceAtAsync(m.Home.YesToken, at, ct) is not { } home) return false;
        if (await dataApi.GetPriceAtAsync(m.Away.YesToken, at, ct) is not { } away) return false;

        var (team, mid) = home <= away ? (m.Home, home) : (m.Away, away);

        // The history holds the middle of the book; the next whole cent above it stands in for the ask.
        var price = Math.Floor(mid * 100m) / 100m + 0.01m;
        if (price > _opt.FootballMaxPrice)
        {
            _decided[m.Id] = null;
            log.LogInformation("FOOTBALL SKIP {Match}: {Team} costs {Price}, over {Max}", m.Title, team.Name, price, _opt.FootballMaxPrice);
            return true;
        }

        var shares = Math.Max(PolymarketOptions.MinOrderShares, Math.Ceiling(_opt.FootballStakeUsd / price));
        var cost = shares * price * (1m + team.FeeRate * (1m - price));
        _decided[m.Id] = new Buy(team, price, shares, cost);
        log.LogInformation("FOOTBALL WOULD BUY {Shares} x {Team} @ {Price} (${Cost:0.00} with the fee) | kick-off {Start} | {Match}",
            shares, team.Name, price, cost, m.Start, m.Title);
        return true;
    }

    private void RecordResult(FootballMatch m, Buy buy)
    {
        // The team object kept with the buy predates the result; read it from the fresh match.
        var won = (m.Home.YesToken == buy.Team.YesToken ? m.Home : m.Away).Won;
        if (won is not { } w)
        {
            _decided[m.Id] = null;
            log.LogInformation("FOOTBALL RESULT {Match}: refunded, not counted", m.Title);
            return;
        }

        var pnl = (w ? buy.Shares : 0m) - buy.Cost;
        _results[m.Id] = (buy, w, pnl);
        log.LogInformation("FOOTBALL RESULT {Match}: {Team} bought at {Price} {Outcome}, P&L ${Pnl:0.00}",
            m.Title, buy.Team.Name, buy.Price, w ? "won" : "did not win", pnl);
    }

    private void LogTotals()
    {
        var all = _results.Values;
        log.LogInformation(
            "Football trial total since {Since}: {Bought} bought, {Won} won, P&L ${Pnl:0.00} on ${Cost:0.00}, {Skipped} matches skipped",
            Since, all.Count, all.Count(r => r.Won), all.Sum(r => r.Pnl), all.Sum(r => r.Buy.Cost), _decided.Values.Count(b => b is null));

        var low = 0m;
        foreach (var high in Bands)
        {
            var group = all.Where(r => r.Buy.Price > low && r.Buy.Price <= high).ToList();
            if (group.Count > 0)
                log.LogInformation("Football trial, bought above {Low} up to {High}: {Bought} bought, {Won} won, P&L ${Pnl:0.00}",
                    low, Math.Min(high, _opt.FootballMaxPrice), group.Count, group.Count(r => r.Won), group.Sum(r => r.Pnl));
            low = high;
        }
    }
}
