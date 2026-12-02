namespace CryptoDecision.Shared.Bot;

/// <summary>
/// Pure risk arithmetic over a bot configuration and its realised trade history: no
/// database, no state, so every rule is directly testable.
/// </summary>
public static class RiskEngine
{
    /// <summary>The round-trip cost assumed when none is passed.</summary>
    public const decimal DefaultRoundTripFeeRate = TradingCosts.TakerRoundTrip;

    /// <summary>
    /// Above this required win rate a configuration is treated as unachievable: sustained
    /// edges beyond ~65% on liquid crypto pairs are vanishingly rare.
    /// </summary>
    public const decimal ImplausibleWinRate = 0.70m;

    /// <summary>Below this reward:risk ratio a configuration is flagged as inverted.</summary>
    public const decimal MinHealthyRewardRisk = 0.8m;

    // ── Expectancy ────────────────────────────────────────────────────────────

    /// <summary>
    /// What a configuration mathematically requires in order to make money, before any
    /// judgement about whether the strategy can deliver it.
    /// </summary>
    public static ExpectancyProfile Expectancy(
        decimal takeProfitPct,
        decimal stopLossPct,
        decimal roundTripFeeRate = DefaultRoundTripFeeRate)
    {
        // Fees are paid on both legs either way: they shrink the win and widen the loss.
        var netWinPct  = takeProfitPct - roundTripFeeRate;
        var netLossPct = stopLossPct  + roundTripFeeRate;

        var denominator = netWinPct + netLossPct;

        // Breakeven win rate: p·netWin = (1-p)·netLoss  →  p = netLoss / (netWin + netLoss)
        var breakevenWinRate = denominator > 0m
            ? netLossPct / denominator
            : 1m;

        var rewardRisk = netLossPct > 0m ? netWinPct / netLossPct : 0m;

        return new ExpectancyProfile(
            TakeProfitPct:    takeProfitPct,
            StopLossPct:      stopLossPct,
            RoundTripFeeRate: roundTripFeeRate,
            NetWinPct:        netWinPct,
            NetLossPct:       netLossPct,
            RewardRiskRatio:  rewardRisk,
            BreakevenWinRate: Math.Clamp(breakevenWinRate, 0m, 1m));
    }

    // ── Configuration validation ──────────────────────────────────────────────

    /// <summary>
    /// Checks a configuration for setups that cannot profit or that risk more than the
    /// account. Returns findings; the caller decides whether to warn or refuse to start.
    /// </summary>
    /// <param name="geometry">
    /// The exit geometry the strategy will actually place. When supplied, expectancy and
    /// exposure are computed on it rather than on bot_config's percentages. Null is correct
    /// for a strategy that genuinely exits on the configured percentages.
    /// </param>
    /// <param name="leverage">
    /// Leverage at the venue. Margin (notional / leverage) is what the account has to find.
    /// 1 is the safe default and right for spot.
    /// </param>
    public static RiskAssessment Validate(
        BotOptions opts,
        decimal roundTripFeeRate = DefaultRoundTripFeeRate,
        StrategyRiskProfile? geometry = null,
        decimal leverage = 1m)
    {
        var findings = new List<RiskFinding>();

        var profile = geometry is { StopPct: > 0m } g
            ? Expectancy(g.TargetPct, g.StopPct, roundTripFeeRate)
            : Expectancy(opts.TakeProfitPct, opts.StopLossPct, roundTripFeeRate);

        // ── Fees swallowing the target ──
        if (profile.NetWinPct <= 0m)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Critical,
                "TAKE_PROFIT_BELOW_FEES",
                $"Take profit {profile.TakeProfitPct:P2} does not cover the {roundTripFeeRate:P2} " +
                "round-trip fee. Every winning trade still loses money."));
        }
        else if (roundTripFeeRate / profile.TakeProfitPct > 0.33m)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Warning,
                "FEES_DOMINATE_TARGET",
                $"Fees consume {roundTripFeeRate / profile.TakeProfitPct:P0} of the " +
                $"{profile.TakeProfitPct:P2} target. Widen the target or trade less often."));
        }

        // ── The fallback, judged as a fallback ──
        // Only used by a position whose geometry could not be written, so an unsound pair
        // is a warning, not a reason to refuse the whole configuration.
        if (geometry is { StopPct: > 0m })
        {
            var fallback = Expectancy(opts.TakeProfitPct, opts.StopLossPct, roundTripFeeRate);

            if (fallback.NetWinPct <= 0m || fallback.BreakevenWinRate >= ImplausibleWinRate)
                findings.Add(new RiskFinding(
                    RiskSeverity.Warning,
                    "FALLBACK_TPSL_UNSOUND",
                    $"The configured {opts.TakeProfitPct:P2}/{opts.StopLossPct:P2} pair needs a " +
                    $"{fallback.BreakevenWinRate:P1} win rate. It is not what this strategy exits " +
                    "on — it applies only to a position whose stop and target could not be " +
                    "persisted — but that path exists, and a trade that falls into it would be " +
                    "managed by this."));
        }

        // ── Inverted reward:risk ──
        if (profile.BreakevenWinRate >= ImplausibleWinRate)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Critical,
                "IMPLAUSIBLE_WIN_RATE",
                $"This TP/SL needs a {profile.BreakevenWinRate:P1} win rate just to break even " +
                $"(reward:risk {profile.RewardRiskRatio:F2}:1). One loss undoes " +
                $"{(profile.NetWinPct > 0m ? Math.Round(profile.NetLossPct / profile.NetWinPct, 1) : 0m)} wins."));
        }
        else if (profile.RewardRiskRatio < MinHealthyRewardRisk)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Warning,
                "LOW_REWARD_RISK",
                $"Reward:risk is {profile.RewardRiskRatio:F2}:1, so a {profile.BreakevenWinRate:P1} " +
                "win rate is required to break even."));
        }

        // ── Aggregate exposure ──
        var strategyCount = Math.Max(1, opts.ActiveStrategies?.Count ?? 1);
        var perStrategy   = strategyCount * Math.Max(1, opts.MaxOpenTradesPerStrategy);

        // The account-wide ceiling is the real bound whenever it is lower.
        var maxConcurrent = opts.MaxOpenTotal > 0
            ? Math.Min(perStrategy, opts.MaxOpenTotal)
            : perStrategy;

        // A ceiling above what the per-strategy caps allow can never bind.
        if (opts.MaxOpenTotal > 0 && opts.MaxOpenTotal > perStrategy)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Warning,
                "ACCOUNT_LIMIT_INERT",
                $"max_open_total is {opts.MaxOpenTotal} but at most {perStrategy} position(s) can " +
                $"be open ({strategyCount} strategies × {opts.MaxOpenTradesPerStrategy}), so the " +
                "account-wide ceiling can never bind. Lower it below that, or accept that the " +
                "per-strategy limits are the only ones in force."));
        }

        // Notional per position, sized the way orders are: risk-based sizing uses
        // capital × risk_pct / stop_pct, not position_pct.
        var notionalPctPerPosition = geometry is { StopPct: > 0m } sized
            ? opts.RiskPctPerTrade / sized.StopPct
            : opts.PositionPctOfCapital;

        var maxExposurePct = maxConcurrent * notionalPctPerPosition;

        // On a leveraged venue the account has to find margin, not notional.
        var lever     = leverage > 0m ? leverage : 1m;
        var marginPct = maxExposurePct / lever;

        var sizingBasis = geometry is { StopPct: > 0m } b
            ? $"risk {opts.RiskPctPerTrade:P2} over a {b.StopPct:P2} stop = " +
              $"{notionalPctPerPosition:P0} of capital per position"
            : $"{opts.PositionPctOfCapital:P0} of capital per position";

        if (marginPct > 1m)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Critical,
                "OVER_ALLOCATED",
                $"{maxConcurrent} concurrent position(s) at {sizingBasis} is {maxExposurePct:P0} " +
                $"of capital in notional, needing {marginPct:P0} of it as margin at {lever:F0}x. " +
                "This exceeds the account."));
        }
        else if (marginPct > 0.60m)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Warning,
                "HIGH_EXPOSURE",
                $"Worst-case exposure is {maxExposurePct:P0} of capital in notional across " +
                $"{maxConcurrent} position(s) ({sizingBasis}), or {marginPct:P0} as margin at " +
                $"{lever:F0}x."));
        }

        // ── Worst-case drawdown vs the daily loss limit ──
        // If every open position stops out together, does the daily limit even bind?
        var worstCaseLossPct = maxExposurePct * profile.NetLossPct;
        if (worstCaseLossPct > opts.DailyLossLimitPct)
        {
            findings.Add(new RiskFinding(
                RiskSeverity.Warning,
                "DAILY_LIMIT_UNREACHABLE_IN_TIME",
                $"All positions stopping out at once costs {worstCaseLossPct:P1} of capital, " +
                $"past the {opts.DailyLossLimitPct:P1} daily limit. The limit is only checked " +
                "between evaluation cycles, so it cannot prevent this."));
        }

        return new RiskAssessment(profile, findings);
    }

    // ── Circuit breakers over realised history ────────────────────────────────

    /// <summary>
    /// Evaluates stop conditions against closed trades, newest first. Returns the first
    /// breach found, or null when trading may continue.
    /// </summary>
    public static CircuitBreak? CheckCircuitBreakers(
        IReadOnlyList<BotTrade> closedTradesNewestFirst,
        BotOptions opts,
        decimal todayPnlUsd,
        int maxConsecutiveLosses = 5,
        decimal maxDrawdownPct = 0.20m)
    {
        // ── Daily loss limit ──
        var dailyLimitUsd = opts.CapitalUsd * opts.DailyLossLimitPct;
        if (todayPnlUsd <= -dailyLimitUsd)
        {
            return new CircuitBreak(
                "DAILY_LOSS_LIMIT",
                $"Today's P&L {todayPnlUsd:C2} breached the {dailyLimitUsd:C2} daily limit.");
        }

        if (closedTradesNewestFirst.Count == 0) return null;

        // ── Consecutive losses ──
        // A claim about one signal, so each strategy's streak is walked over its own trades
        // only (interleaved strategies would otherwise break every streak) and within a
        // bounded window (so a streak cannot span a strategy rewrite). The window is derived
        // from the entry cap so the breaker always remains reachable.
        var perDay      = Math.Max(1, opts.MaxEntriesPerDay);
        var streakDays  = Math.Max(2, (int)Math.Ceiling((double)maxConsecutiveLosses / perDay) * 2);
        var streakSince = DateTime.UtcNow - TimeSpan.FromDays(streakDays);

        var strategies = closedTradesNewestFirst
            .Select(t => t.Strategy)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var strat in strategies)
        {
            var streak = 0;

            foreach (var trade in closedTradesNewestFirst
                         .Where(t => string.Equals(t.Strategy, strat, StringComparison.OrdinalIgnoreCase)))
            {
                if ((trade.ClosedAt ?? trade.OpenedAt) < streakSince) break;
                if ((trade.PnlUsd ?? 0m) >= 0m) break;

                streak++;
            }

            if (streak >= maxConsecutiveLosses)
            {
                return new CircuitBreak(
                    "CONSECUTIVE_LOSSES",
                    $"{streak} losing {strat} trades in a row within {streakDays} days " +
                    $"(limit {maxConsecutiveLosses}). That signal is likely out of regime. " +
                    "The breaker halts the whole bot, not just this strategy — one rule " +
                    "losing repeatedly is not a reason to trust the others unattended.");
            }
        }

        // ── Peak-to-trough drawdown on the realised equity curve ──
        var drawdown = MaxDrawdownPct(closedTradesNewestFirst, opts.CapitalUsd);
        if (drawdown >= maxDrawdownPct)
        {
            return new CircuitBreak(
                "MAX_DRAWDOWN",
                $"Realised drawdown {drawdown:P1} reached the {maxDrawdownPct:P1} limit.");
        }

        return null;
    }

    /// <summary>
    /// Largest peak-to-trough decline of the realised equity curve, as a fraction of peak
    /// equity. Input is newest-first; the curve is walked chronologically.
    /// </summary>
    public static decimal MaxDrawdownPct(
        IReadOnlyList<BotTrade> closedTradesNewestFirst, decimal startingCapital)
    {
        if (startingCapital <= 0m || closedTradesNewestFirst.Count == 0) return 0m;

        var equity   = startingCapital;
        var peak     = startingCapital;
        var maxDrop  = 0m;

        for (var i = closedTradesNewestFirst.Count - 1; i >= 0; i--)
        {
            equity += closedTradesNewestFirst[i].PnlUsd ?? 0m;
            if (equity > peak) peak = equity;
            if (peak <= 0m) continue;

            var drop = (peak - equity) / peak;
            if (drop > maxDrop) maxDrop = drop;
        }

        return maxDrop;
    }
}

public enum RiskSeverity
{
    /// <summary>Worth surfacing, but trading may proceed.</summary>
    Warning,
    /// <summary>The configuration cannot profit, or risks more than the account.</summary>
    Critical,
}

public sealed record RiskFinding(RiskSeverity Severity, string Code, string Message);

/// <summary>
/// The exit geometry a strategy will actually place, at its narrowest. Reported by the
/// strategy because bot_config's take_profit_pct / stop_loss_pct are only a fallback.
/// </summary>
/// <param name="Strategy">The name this profile belongs to, for the log line.</param>
/// <param name="StopPct">Narrowest stop this configuration can produce, as a fraction.</param>
/// <param name="TargetPct">The target that goes with that stop, as a fraction.</param>
/// <param name="Basis">Where the two numbers came from, in one sentence.</param>
public sealed record StrategyRiskProfile(
    string  Strategy,
    decimal StopPct,
    decimal TargetPct,
    string  Basis);

/// <summary>What a TP/SL pair requires arithmetically, net of fees.</summary>
public sealed record ExpectancyProfile(
    decimal TakeProfitPct,
    decimal StopLossPct,
    decimal RoundTripFeeRate,
    decimal NetWinPct,
    decimal NetLossPct,
    decimal RewardRiskRatio,
    decimal BreakevenWinRate
)
{
    /// <summary>How many winning trades a single loss cancels out.</summary>
    public decimal WinsPerLoss => NetWinPct > 0m ? NetLossPct / NetWinPct : decimal.MaxValue;
}

public sealed record RiskAssessment(
    ExpectancyProfile Expectancy,
    IReadOnlyList<RiskFinding> Findings
)
{
    public IEnumerable<RiskFinding> Critical => Findings.Where(f => f.Severity == RiskSeverity.Critical);
    public IEnumerable<RiskFinding> Warnings => Findings.Where(f => f.Severity == RiskSeverity.Warning);
}

public sealed record CircuitBreak(string Code, string Message);
