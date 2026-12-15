namespace CryptoDecision.Shared.Bot;

/// <summary>Pure risk arithmetic over a bot configuration and its realised trade history.</summary>
public static class RiskEngine
{
    /// <summary>The round-trip cost assumed when none is passed.</summary>
    public const decimal DefaultRoundTripFeeRate = TradingCosts.TakerRoundTrip;

    /// <summary>Above this breakeven win rate a configuration is treated as unachievable.</summary>
    public const decimal ImplausibleWinRate = 0.70m;

    /// <summary>Below this reward:risk ratio a configuration is flagged as inverted.</summary>
    public const decimal MinHealthyRewardRisk = 0.8m;

    /// <summary>What a TP/SL pair requires arithmetically to make money, net of fees.</summary>
    public static ExpectancyProfile Expectancy(
        decimal takeProfitPct,
        decimal stopLossPct,
        decimal roundTripFeeRate = DefaultRoundTripFeeRate)
    {
        // Fees shrink the win and widen the loss.
        var netWinPct  = takeProfitPct - roundTripFeeRate;
        var netLossPct = stopLossPct  + roundTripFeeRate;

        var denominator = netWinPct + netLossPct;

        // p·netWin = (1-p)·netLoss  →  p = netLoss / (netWin + netLoss)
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

    /// <summary>
    /// Flags configurations that cannot profit or that risk more than the account.
    /// <paramref name="geometry"/>, when given, replaces bot_config's TP/SL percentages.
    /// </summary>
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

        // The configured pair only manages a position whose geometry could not be written,
        // so an unsound one is a warning.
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

        var strategyCount = Math.Max(1, opts.ActiveStrategies?.Count ?? 1);
        var maxConcurrent = strategyCount * Math.Max(1, opts.MaxOpenTradesPerStrategy);

        // Sized like EntrySizing: fixed amount when set, else capital × risk_pct / stop_pct.
        var stopPct = geometry?.StopPct ?? 0m;
        var fixedAmount = opts.FixedNotionalUsd > 0m && opts.CapitalUsd > 0m;

        var notionalPctPerPosition = fixedAmount
            ? opts.FixedNotionalUsd / opts.CapitalUsd
            : stopPct > 0m ? opts.RiskPctPerTrade / stopPct : 0m;

        var maxExposurePct = maxConcurrent * notionalPctPerPosition;

        var lever     = leverage > 0m ? leverage : 1m;
        var marginPct = maxExposurePct / lever;

        var sizingBasis = fixedAmount
            ? $"${opts.FixedNotionalUsd:F0} per trade = {notionalPctPerPosition:P0} of capital per position"
            : $"risk {opts.RiskPctPerTrade:P2} over a {stopPct:P2} stop = " +
              $"{notionalPctPerPosition:P0} of capital per position";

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

        // Every open position stopping out together can overshoot the daily limit.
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

    /// <summary>Returns the first breached stop condition over closed trades (newest first), or null.</summary>
    public static CircuitBreak? CheckCircuitBreakers(
        IReadOnlyList<BotTrade> closedTradesNewestFirst,
        BotOptions opts,
        decimal todayPnlUsd,
        int maxConsecutiveLosses = 5,
        decimal maxDrawdownPct = 0.20m)
    {
        var dailyLimitUsd = opts.CapitalUsd * opts.DailyLossLimitPct;
        if (todayPnlUsd <= -dailyLimitUsd)
        {
            return new CircuitBreak(
                "DAILY_LOSS_LIMIT",
                $"Today's P&L {todayPnlUsd:C2} breached the {dailyLimitUsd:C2} daily limit.");
        }

        if (closedTradesNewestFirst.Count == 0) return null;

        // Streaks are per strategy and windowed; the window scales with the entry cap so
        // the breaker stays reachable.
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

        var drawdown = CurrentDrawdownPct(closedTradesNewestFirst, opts.CapitalUsd, opts.DrawdownSince);
        if (drawdown >= maxDrawdownPct)
        {
            return new CircuitBreak(
                "MAX_DRAWDOWN",
                $"Realised equity is {drawdown:P1} below its peak" +
                (opts.DrawdownSince is { } since ? $" since {since:yyyy-MM-dd HH:mm} UTC" : "") +
                $", at or past the {maxDrawdownPct:P1} limit.");
        }

        return null;
    }

    /// <summary>
    /// How far realised equity sits below its peak NOW, as a fraction of that peak. Only trades
    /// closed at or after <paramref name="since"/> move the peak; earlier ones set the starting
    /// equity. Not the worst drop ever: that never shrinks, and a breaker on it re-trips
    /// forever, because a disabled bot cannot trade its way back above an old peak.
    /// </summary>
    public static decimal CurrentDrawdownPct(
        IReadOnlyList<BotTrade> closedTradesNewestFirst, decimal startingCapital, DateTime? since = null)
    {
        if (startingCapital <= 0m || closedTradesNewestFirst.Count == 0) return 0m;

        var equity = startingCapital;
        var peak   = decimal.MinValue;

        // Oldest first: before the window only equity moves, inside it the peak follows.
        for (var i = closedTradesNewestFirst.Count - 1; i >= 0; i--)
        {
            var t = closedTradesNewestFirst[i];
            var inWindow = since is null || (t.ClosedAt ?? t.OpenedAt) >= since.Value;

            if (inWindow && peak == decimal.MinValue) peak = equity;   // window opens at this equity
            equity += t.PnlUsd ?? 0m;
            if (inWindow && equity > peak) peak = equity;
        }

        if (peak == decimal.MinValue || peak <= 0m) return 0m;   // nothing closed in the window
        return Math.Max(0m, (peak - equity) / peak);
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

/// <summary>The narrowest exit geometry a strategy will actually place (fractions).</summary>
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
