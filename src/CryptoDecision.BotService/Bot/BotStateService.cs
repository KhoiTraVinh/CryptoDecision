using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.Bot;

/// <summary>Thread-safe in-process bot state: running flag, open trades, cooldowns and stats.</summary>
public sealed class BotStateService
{
    private readonly object _lock = new();

    private bool             _isRunning;
    private List<BotTrade>   _openTrades   = new();
    private DateTime?        _lastEvalAt;
    private DateTime?        _runningSince;
    private readonly Dictionary<string, DateTime> _lastEntryAtByStrategy = new(StringComparer.OrdinalIgnoreCase);

    private decimal _totalPnlUsd;
    private int     _totalTrades;
    private int     _winCount;
    private int     _lossCount;

    public BotOptions Options { get; private set; } = new();

    // ── Control ───────────────────────────────────────────────────────────────

    public void Start(BotOptions opts)
    {
        lock (_lock)
        {
            // Start is also called every cycle to pick up config changes.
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

            // So the halt is not read as a clock jump when the bot is re-armed.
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

    /// <summary>Takes over positions open at startup and seeds the cooldown from them.</summary>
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

    /// <summary>Stamps a cycle start; returns the gap since the previous one, or null on the first.</summary>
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

    /// <summary>Folds one close into the stats; a zero P&amp;L is neither a win nor a loss.</summary>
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

            // Only the configured symbol is managed, so only it is counted.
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
