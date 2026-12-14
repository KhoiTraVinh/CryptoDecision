using CryptoDecision.PolymarketService.Polymarket;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// Both-sides test: rest a buy at level x on both sides while the price is inside (x, 1-x).
/// One attempt per market, never re-armed. A market is done once a leg was placed, or the
/// exchange shows a pair-level order or position, which keeps restarts safe. Own file so it deletes cleanly.
/// </summary>
public sealed partial class EsportsEntryWorker
{
    /// <summary>Markets already paired: placed this run, or a pair leg held.</summary>
    private readonly HashSet<string> _pairConditions = [];

    /// <summary>Tokens with a pair-level buy seen on the book. Never cleared.</summary>
    private readonly HashSet<string> _pairOrderTokens = [];

    private bool IsPairOrder(OpenOrder o) => _opt.IsPairLeg(o.Price);

    /// <summary>
    /// FNV-1a of the whole condition id: stable across restarts (unlike GetHashCode), and v2 ids
    /// end in 30 zero digits, so their tail cannot be used.
    /// </summary>
    private decimal PairLevelFor(string conditionId)
    {
        var h = 2166136261u;
        foreach (var c in conditionId.ToLowerInvariant())
            h = unchecked((h ^ c) * 16777619u);
        return _opt.PairLevels[(int)(h % (uint)_opt.PairLevels.Count)];
    }

    private async Task RunPairsAsync(CancellationToken ct)
    {
        if (_opt.PairGames.Count == 0) return;

        var todo = _markets
            .Where(m => _opt.PairGames.Contains(m.Game)
                        && !_pairConditions.Contains(m.ConditionId)
                        && !m.TokenIds.Any(_pairOrderTokens.Contains))
            .ToList();
        if (todo.Count == 0) return;

        var books = await clob.GetBooksAsync(todo.SelectMany(m => m.TokenIds).Distinct().ToList(), ct);

        foreach (var m in todo)
        {
            var level = PairLevelFor(m.ConditionId);

            // Both asks above the level, so both buys rest instead of crossing.
            var asks = m.TokenIds
                .Select(t => books.TryGetValue(t, out var b) ? b.BestAsk : null)
                .ToList();
            if (asks.Any(a => a is null || a.Value <= level)) continue;

            var shares = _opt.PairShares;
            var notional = shares * level;

            if (_opt.DryRun)
            {
                _pairConditions.Add(m.ConditionId);
                log.LogInformation("WOULD PAIR {Shares} x {A} + {Shares} x {B} @ {Level} (asks {AskA}/{AskB}) | {Game} | {Question}",
                    shares, m.Outcomes[0], shares, m.Outcomes[1], level, asks[0], asks[1], m.Game, m.Question);
                continue;
            }

            var placedLegs = 0;
            for (var i = 0; i < m.TokenIds.Count; i++)
            {
                var result = await clob.PlaceRestingBuyAsync(m.TokenIds[i], level, shares, m.NegRisk, ct);
                if (!result.Ok)
                {
                    log.LogWarning("PAIR leg rejected for {Outcome} @ {Level} on {Question}: {Error}",
                        m.Outcomes[i], level, m.Question, result.Error);

                    // First leg refused: nothing exposed, retry next cycle.
                    if (placedLegs == 0) break;
                    continue;
                }

                // Marked on the first accepted leg, so a failed second leg never re-places the first.
                _pairConditions.Add(m.ConditionId);
                _restingOrders[result.OrderId!] = (m.TokenIds[i], level);
                _committedToday += notional;
                _ordersSent++;
                placedLegs++;

                log.LogInformation(
                    "PAIR REST {Shares} x {Outcome} @ {Level} (leg {Leg}/2, ask now {Ask}) | {Game} | vol ${Volume} | order {OrderId} | {Question}",
                    shares, m.Outcomes[i], level, i + 1, asks[i], m.Game, m.VolumeUsd.ToString("0"), result.OrderId, m.Question);
            }

            if (placedLegs == 1)
                log.LogWarning("PAIR on {Question} has only one leg resting - it is now a plain bet on that side", m.Question);
        }
    }
}
