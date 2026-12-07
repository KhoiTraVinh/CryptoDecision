using CryptoDecision.PolymarketService.Polymarket;

namespace CryptoDecision.PolymarketService;

/// <summary>
/// TEST STRATEGY (2026-12-07, by the user's choice, for a few days): rest a buy at the same
/// level x on both sides of a match while its price sits between x and 1-x. Both fill when
/// the price swings through the band, locking 1 - 2x a share pair; when only one fills, it
/// is the side that lost. Measured on real trades before building it showed no edge - see
/// PolymarketOptions.PairGamesCsv. Separate file so the whole test comes out in one delete.
///
/// One attempt per market, never re-armed: a leg the exchange cancels stays cancelled.
/// Re-arming would need the same fill-versus-cancel guards as the 1c path, and a test
/// should not risk buying one side twice. A market is "done" once either leg was placed by
/// this process, or the exchange shows a pair-level buy or a pair-level position on it -
/// which is what makes a restart safe without a database.
/// </summary>
public sealed partial class EsportsEntryWorker
{
    /// <summary>Markets already paired: placed this run, or a pair leg held.</summary>
    private readonly HashSet<string> _pairConditions = [];

    /// <summary>Tokens with a pair-level buy seen on the book. Kept, never cleared.</summary>
    private readonly HashSet<string> _pairOrderTokens = [];

    private bool IsPairOrder(OpenOrder o) => _opt.IsPairLeg(o.Price);

    /// <summary>
    /// The level this market tests: an FNV-1a hash of the whole condition id. Not
    /// string.GetHashCode, which changes per process - a restart must pick the same level.
    /// Not the id's last digits either: v2 condition ids end in 30 zero digits, which sent
    /// every market of the first run to the same level.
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

            // Both asks above the level, so both buys rest instead of crossing. This is the
            // price sitting inside (x, 1-x): a lopsided match waits until it comes back, if ever.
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

                    // First leg refused: nothing is exposed, try the market again next cycle.
                    if (placedLegs == 0) break;
                    continue;
                }

                // Marked after the first accepted leg, so a failed second leg is never
                // retried by placing the first one again.
                _pairConditions.Add(m.ConditionId);
                _restingOrders[result.OrderId!] = m.TokenIds[i];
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
