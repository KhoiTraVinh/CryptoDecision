using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.Bot;

/// <summary>
/// In-process state of the trading bot: running flag, open trades, per-strategy cooldowns
/// and P&amp;L aggregates. Thread-safe.
/// </summary>
public sealed class BotStateService
{
    private readonly object _lock = new();

    private bool             _isRunning    = false;
    private List<BotTrade>   _openTrades   = new();
    private DateTime?        _lastEvalAt   = null;
    private DateTime?        _runningSince = null;
    private readonly Dictionary<string, DateTime> _lastEntryAtByStrategy = new(StringComparer.OrdinalIgnoreCase);

    // Aggregate stats (in-memory, reconciled from DB on start)
    private decimal _totalPnlUsd = 0m;
    private int     _totalTrades = 0;
    private int     _winCount    = 0;
    private int     _lossCount   = 0;

    public BotOptions Options { get; private set; } = new();

    // ── Control ───────────────────────────────────────────────────────────────

    public void Start(BotOptions opts)
    {
        lock (_lock)
        {
            // Stamped only on the transition into running: Start is also called every
            // cycle to pick up config changes.
            if (!_isRunning) _runningSince = DateTime.UtcNow;

            _isRunning = true;
            Options    = opts;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _isRunning    = false;
            _runningSince = null;

            // Forget the last cycle stamp, so the first cycle after re-arming is trusted
            // instead of reading the whole halt as a clock jump — which would skip the
            // timeout check on exactly the positions that expired during the halt.
            _lastEvalAt = null;
        }
    }

    public bool IsRunning { get { lock (_lock) return _isRunning; } }

    /// <summary>When the bot last went from stopped to running, or null if stopped.</summary>
    public DateTime? RunningSince { get { lock (_lock) return _runningSince; } }

    // ── Open trades ───────────────────────────────────────────────────────────

    public IReadOnlyList<BotTrade> GetOpenTrades()
    {
        lock (_lock) return _openTrades.ToList();
    }

    public void AddOpenTrade(BotTrade t)
    {
        lock (_lock) _openTrades.Add(t);
    }

    /// <summary>
    /// Takes over positions already open at startup. The per-strategy cooldown is seeded from
    /// them too, so a restart (or crash loop) cannot bypass entry pacing.
    /// </summary>
    public void SeedOpenTrades(IReadOnlyList<BotTrade> openTrades)
    {
        lock (_lock) _openTrades = openTrades.ToList();

        SeedLastEntries(openTrades
            .GroupBy(t => t.Strategy)
            .ToDictionary(g => g.Key, g => g.Max(t => t.OpenedAt)));
    }

    public void RemoveOpenTrade(long id)
    {
        lock (_lock)
        {
            var t = _openTrades.FirstOrDefault(x => x.Id == id);
            if (t != null) _openTrades.Remove(t);
        }
    }

    // ── Eval & Cooldown ───────────────────────────────────────────────────────

    /// <summary>
    /// Stamps the start of an evaluation cycle and returns the gap since the previous one,
    /// or null on the first cycle. The gap is how a wall-clock jump (e.g. after host suspend)
    /// is detected; the timeout is the only exit that trusts the clock alone.
    /// </summary>
    public TimeSpan? TouchEval()
    {
        lock (_lock)
        {
            var previous = _lastEvalAt;
            _lastEvalAt  = DateTime.UtcNow;
            return previous is { } p ? _lastEvalAt.Value - p : null;
        }
    }

    public DateTime? LastEvalAt { get { lock (_lock) return _lastEvalAt; } }

    /// <summary>Seeds per-strategy last-entry times, keeping whichever is later.</summary>
    public void SeedLastEntries(IReadOnlyDictionary<string, DateTime> lastEntries)
    {
        lock (_lock)
            foreach (var (strategy, at) in lastEntries)
                if (!_lastEntryAtByStrategy.TryGetValue(strategy, out var known) || at > known)
                    _lastEntryAtByStrategy[strategy] = at;
    }

    public void SetLastEntryAt(string strategy, DateTime dt)
    {
        lock (_lock) _lastEntryAtByStrategy[strategy] = dt;
    }
    public DateTime? GetLastEntryAt(string strategy)
    {
        lock (_lock)
            return _lastEntryAtByStrategy.TryGetValue(strategy, out var dt) ? dt : null;
    }

    // ── Stats ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Folds one closed trade into the counters. A zero P&amp;L is neither a win nor a loss,
    /// so win + loss can be less than total.
    /// </summary>
    public void RecordClose(decimal pnlUsd)
    {
        lock (_lock)
        {
            _totalTrades++;
            _totalPnlUsd += pnlUsd;
            if      (pnlUsd > 0m) _winCount++;
            else if (pnlUsd < 0m) _lossCount++;
        }
    }

    public void SeedStats(IReadOnlyList<BotTrade> history)
    {
        lock (_lock)
        {
            _totalPnlUsd = 0; _totalTrades = 0; _winCount = 0; _lossCount = 0;
            foreach (var t in history.Where(t => t.Status is "CLOSED" or "STOPPED"))
            {
                _totalTrades++;
                var p = t.PnlUsd ?? 0m;
                _totalPnlUsd += p;
                if      (p > 0m) _winCount++;
                else if (p < 0m) _lossCount++;
            }
        }
    }

    public BotStatus GetStatus()
    {
        lock (_lock)
        {
            var cap = Options.CapitalUsd;

            // Only positions in the configured symbol are managed, so only those are counted.
            var openCount = _openTrades.Count(t =>
                string.Equals(t.Symbol, Options.Symbol, StringComparison.OrdinalIgnoreCase));

            return new BotStatus(
                IsRunning      : _isRunning,
                PaperMode      : Options.PaperMode,
                Symbol         : Options.Symbol,
                CapitalUsd     : cap,
                TotalPnlUsd    : _totalPnlUsd,
                TotalPnlPct    : cap > 0 ? _totalPnlUsd / cap : 0m,
                TotalTrades    : _totalTrades,
                WinCount       : _winCount,
                LossCount      : _lossCount,
                OpenTradeCount : openCount,
                LastEvalAt     : _lastEvalAt);
        }
    }
}
