using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>
/// The trading loop for one account: polls its bot_config row for start/stop and writes
/// the heartbeat and stats back there.
/// </summary>
public sealed class TradingBotService(
    BotStateService       state,
    StrategyEvaluator     strategy,
    IOrderEngine          orderEngine,
    BotRepository         repo,
    BotConfigRepository   configRepo,
    SignalOutcomeRepository signals,
    OkxOptions            okxOptions,
    BotAccount            account,
    ILogger<TradingBotService> log) : BackgroundService
{
    private bool _warnedMissingConfig;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation(
            "[TradingBot] Worker Service started for {Account}. Polling its bot_config row for commands...",
            account);

        // Seed from this symbol and mode only, so paper results never blend into live P&L.
        var seedConfig = await configRepo.GetConfigAsync(stoppingToken);
        var history    = await repo.GetRecentTradesAsync(500, stoppingToken);

        if (seedConfig is not null)
        {
            var seedMode = seedConfig.PaperMode ? "PAPER" : "LIVE";
            state.SeedStats(history
                .Where(t => string.Equals(t.Symbol, seedConfig.Symbol, StringComparison.OrdinalIgnoreCase))
                .Where(t => string.Equals(t.Mode, seedMode, StringComparison.OrdinalIgnoreCase))
                .ToList());
        }
        else
        {
            state.SeedStats(history);
        }

        // Take over anything still open before the loop can open more.
        await RecoverOpenPositionsAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dbConfig = await configRepo.GetConfigAsync(stoppingToken);
                if (dbConfig is null)
                {
                    if (!_warnedMissingConfig)
                    {
                        _warnedMissingConfig = true;
                        log.LogWarning(
                            "[TradingBot] There is no bot_config row for {Account}, so this "
                          + "container is idle and will stay idle until one exists. Create it "
                          + "by cloning the operator's settings: CREATE TEMP TABLE a AS SELECT "
                          + "* FROM bot_config WHERE id = 1; UPDATE a SET id = {Id}, enabled = "
                          + "false; INSERT INTO bot_config SELECT * FROM a;",
                            account, account.Id);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                _warnedMissingConfig = false;

                if (dbConfig.Enabled && !state.IsRunning)
                {
                    if (!PassesRiskGate(dbConfig))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                        continue;
                    }

                    state.Start(dbConfig);
                    log.LogInformation("[TradingBot] bot_config.enabled is true — starting. Strategies: [{Strats}]",
                        string.Join(", ", dbConfig.ActiveStrategies));
                }
                else if (!dbConfig.Enabled && state.IsRunning)
                {
                    state.Stop();
                    log.LogInformation("[TradingBot] bot_config.enabled is false — stopping.");
                }
                else if (dbConfig.Enabled && state.IsRunning)
                {
                    // Pick up config edits made while running.
                    state.Start(dbConfig);
                }

                var opts = state.Options;
                await Task.Delay(TimeSpan.FromSeconds(opts.EvalIntervalSeconds), stoppingToken);

                if (!state.IsRunning) continue;

                // Half the liveness window, so a hung await is cut before the health check
                // calls the loop dead.
                var cycleBudget = BotLiveness.StaleAfter(opts.EvalIntervalSeconds) / 2;

                using var cycleCts =
                    CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cycleCts.CancelAfter(cycleBudget);

                var cycleStarted = DateTime.UtcNow;

                try
                {
                    await EvalCycleAsync(opts, cycleCts.Token);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    var elapsed = (DateTime.UtcNow - cycleStarted).TotalSeconds;

                    // Shutdown is filtered out above, so cycleCts cancelled means the budget
                    // ran out; otherwise a call hit its own timeout.
                    if (cycleCts.IsCancellationRequested)
                    {
                        log.LogError(
                            "[TradingBot] Evaluation cycle exceeded its {Budget} budget and was " +
                            "cancelled after {Elapsed:F0}s. Open positions were not evaluated this " +
                            "cycle; the exchange-side stops are still in force. The loop continues.",
                            cycleBudget, elapsed);
                    }
                    else
                    {
                        log.LogWarning(
                            "[TradingBot] A call inside the evaluation cycle cancelled itself after " +
                            "{Elapsed:F0}s; the {Budget} cycle deadline was NOT reached. Usually an " +
                            "exchange client hitting its own timeout. This cycle is lost, " +
                            "the next one runs normally, and it is not a cycle-budget problem.",
                            elapsed, cycleBudget);
                    }
                }
                finally
                {
                    // The heartbeat means "the worker is alive", even on an early return.
                    if (state.IsRunning)
                    {
                        var status = state.GetStatus();
                        await configRepo.UpdateHeartbeatAsync(
                            status.LastEvalAt ?? DateTime.UtcNow,
                            status.OpenTradeCount,
                            status.TotalTrades,
                            status.TotalPnlUsd,
                            status.WinCount,
                            status.LossCount,
                            stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log.LogError(ex, "[TradingBot] Unhandled error in main loop");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    /// <summary>Adopts open positions from the database; fatal on failure.</summary>
    private async Task RecoverOpenPositionsAsync(CancellationToken ct)
    {
        IReadOnlyList<BotTrade> open;
        try
        {
            open = await repo.GetOpenTradesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogCritical(ex,
                "[TradingBot] Could not read open positions on startup. Refusing to run: the bot " +
                "would open new positions while existing ones go unmanaged.");
            throw;
        }

        // Includes closed trades, so a restart cannot skip the entry cooldown.
        try
        {
            var lastEntries = await repo.GetLastEntryTimesAsync(ct);
            state.SeedLastEntries(lastEntries);

            foreach (var (strategy, at) in lastEntries)
                log.LogInformation("[TradingBot] {Strategy} last entered at {At:O}; cooldown runs from there.",
                    strategy, at);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex,
                "[TradingBot] Could not read last entry times; the entry cooldown starts empty " +
                "after this restart.");
        }

        if (open.Count == 0)
        {
            log.LogInformation("[TradingBot] No open positions to recover.");
            return;
        }

        state.SeedOpenTrades(open);

        var live      = open.Where(t => t.IsLive).ToList();
        var unguarded = live.Count(t => string.IsNullOrEmpty(t.ExitAlgoId));

        log.LogInformation(
            "[TradingBot] Recovered {Total} open position(s): {Paper} paper, {Live} live. " +
            "Exits, stops and timeouts now apply to them again.",
            open.Count, open.Count - live.Count, live.Count);

        if (live.Count > 0)
            log.LogWarning(
                "[TradingBot] Took over {Live} LIVE position(s) worth ${Notional} on {Venues}. " +
                "{Unguarded} of them have no exchange-side stop order and are protected only by " +
                "this process.",
                live.Count, live.Sum(t => t.NotionalUsd),
                string.Join("/", live.Select(t => t.Exchange).Distinct()), unguarded);
    }

    /// <summary>Settles positions the venue closed on its own and returns the ones still open.</summary>
    private async Task<IReadOnlyList<BotTrade>> ReconcileVenueClosuresAsync(
        IReadOnlyList<BotTrade> openTrades, CancellationToken ct)
    {
        var stillOpen = new List<BotTrade>(openTrades.Count);

        foreach (var trade in openTrades)
        {
            try
            {
                var settled = await orderEngine.ReconcileAsync(trade, ct);
                if (settled is null)
                {
                    stillOpen.Add(trade);
                    continue;
                }

                state.RemoveOpenTrade(trade.Id);
                state.RecordClose(settled.PnlUsd ?? 0m);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unknown means still open: never drop a real holding from management.
                log.LogWarning(ex,
                    "[TradingBot] Could not reconcile trade {Id} with the exchange; " +
                    "treating it as still open.", trade.Id);
                stillOpen.Add(trade);
            }
        }

        return stillOpen;
    }

    /// <summary>
    /// False when the configuration cannot honour its execution mode or cannot profit.
    /// Re-run every 30s while enabled, so the bot starts once the setup is fixed.
    /// </summary>
    private bool PassesRiskGate(BotOptions opts)
    {
        var executionRefusal = orderEngine.DescribeRefusal(opts);
        if (executionRefusal is not null)
        {
            log.LogError(
                "[TradingBot] Refusing to start: paper_mode is {PaperMode} and exchange is {Exchange}, " +
                "but {Reason} Fix the deployment or switch to paper mode; the bot will start automatically.",
                opts.PaperMode, opts.Exchange, executionRefusal);
            return false;
        }

        if (!opts.PaperMode)
            log.LogWarning(
                "[TradingBot] LIVE MODE on {Exchange}: orders placed from here commit real funds. " +
                "Capital ${Capital}, amount per trade ${Amount} (0 = risk-based), up to {Max} " +
                "positions per strategy.",
                opts.Exchange, opts.CapitalUsd, opts.FixedNotionalUsd, opts.MaxOpenTradesPerStrategy);

        // Judged on the geometry each strategy places, not bot_config's TP/SL percentages.
        var blocked = false;

        if (opts.ActiveStrategies.Count == 0)
            log.LogWarning(
                "[Risk] bot_config.active_strategies is empty, so nothing was assessed and nothing " +
                "will trade. The loop will run, the heartbeat will look healthy, and no entry will " +
                "ever be evaluated.");

        foreach (var strat in opts.ActiveStrategies)
        {
            var geometry = strategy.DescribeRisk(strat);

            if (geometry is null)
                log.LogWarning(
                    "[Risk] {Strategy} states no exit geometry, so it is judged on bot_config's " +
                    "{Tp:P2}/{Sl:P2} — which is only correct if that is genuinely what it exits on.",
                    strat, opts.TakeProfitPct, opts.StopLossPct);

            var assessment = RiskEngine.Validate(opts, geometry, okxOptions.Leverage);
            var profile    = assessment.Expectancy;

            log.LogInformation(
                "[Risk] {Strategy}: target {Tp:P2} / stop {Sl:P2} → net {NetWin:P2} vs {NetLoss:P2}, " +
                "reward:risk {Rr:F2}:1, breakeven win rate {Be:P1} (one loss undoes {Wins:F1} wins). " +
                "{Basis}",
                strat, profile.TakeProfitPct, profile.StopLossPct, profile.NetWinPct,
                profile.NetLossPct, profile.RewardRiskRatio, profile.BreakevenWinRate,
                profile.WinsPerLoss, geometry?.Basis ?? "from bot_config, no geometry declared");

            foreach (var finding in assessment.Warnings)
                log.LogWarning("[Risk] {Strategy} {Code}: {Message}", strat, finding.Code, finding.Message);

            foreach (var finding in assessment.Critical)
            {
                log.LogError("[Risk] BLOCKING — {Strategy} {Code}: {Message}",
                    strat, finding.Code, finding.Message);
                blocked = true;
            }
        }

        if (!blocked) return true;

        log.LogError(
            "[TradingBot] Refusing to start: the configuration cannot profit as set. " +
            "Adjust the strategy's stop and target settings or position sizing, and the bot will " +
            "start automatically.");

        return false;
    }

    private async Task EvalCycleAsync(BotOptions opts, CancellationToken ct)
    {
        var evalGap = state.TouchEval();

        // A gap outside the liveness window means the wall clock jumped (e.g. host resume).
        var window = BotLiveness.StaleAfter(opts.EvalIntervalSeconds);
        var clockTrusted = evalGap is null
                        || (evalGap.Value >= TimeSpan.Zero && evalGap.Value <= window);

        if (!clockTrusted)
            log.LogError(
                "[TradingBot] The evaluation clock jumped {Gap} between cycles against a {Window} " +
                "expectation. Clock-based exits are suspended for this cycle; price-based exits and " +
                "the exchange-side stops are unaffected.",
                evalGap, window);

        // ── Circuit breakers ──────────────────────────────────────────────────
        // This symbol and mode only, so paper and live results never offset each other.
        var mode     = opts.PaperMode ? "PAPER" : "LIVE";
        var todayPnl = await repo.GetTodayPnlAsync(opts.Symbol, mode, ct);

        var accountTrades = (await repo.GetRecentTradesAsync(500, ct))
            .Where(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
            .Where(t => string.Equals(t.Mode, mode, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var closedTrades = accountTrades
            .Where(t => t.Status is "CLOSED" or "STOPPED")
            .ToList();

        var breach = RiskEngine.CheckCircuitBreakers(closedTrades, opts, todayPnl);
        if (breach is not null)
        {
            // Persisted to bot_config: an in-memory stop is undone by the next poll.
            log.LogError(
                "[TradingBot] Circuit breaker {Code} tripped: {Message} Disabling the bot in " +
                "bot_config — it will NOT restart on its own. Review the trades, then re-arm " +
                "with: UPDATE bot_config SET enabled = true WHERE id = {Account};",
                breach.Code, breach.Message, account.Id);

            try
            {
                // A drawdown trip also restarts its window, so re-arming is not tripped by the same loss.
                await configRepo.StopBotAsync(resetDrawdown: breach.Code == "MAX_DRAWDOWN", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogCritical(ex,
                    "[TradingBot] Circuit breaker {Code} tripped but bot_config could not be " +
                    "updated. The next poll will restart trading. Set enabled = false by hand.",
                    breach.Code);
            }

            state.Stop();
            return;
        }

        var allOpen = await ReconcileVenueClosuresAsync(state.GetOpenTrades(), ct);

        // Only the priced symbol is managed; its price means nothing for other instruments.
        var openTrades = allOpen
            .Where(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var strays = allOpen.Count - openTrades.Count;
        if (strays > 0)
            log.LogWarning(
                "[TradingBot] {Strays} open position(s) are in an instrument other than {Symbol} and " +
                "are NOT being managed — no stop loss, take profit or timeout applies to them. " +
                "Close them manually, or point bot_config.symbol back at them. [{Detail}]",
                strays, opts.Symbol,
                string.Join("; ", allOpen
                    .Where(t => !string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
                    .Select(t => $"id={t.Id} {t.Mode} {t.Side} {t.Symbol}")));

        var currentPrice = await strategy.GetCurrentPriceAsync(opts, ct);

        if (currentPrice is not { } price)
        {
            log.LogError(
                "[TradingBot] No price for {Symbol} from {Exchange}, so this cycle is skipped " +
                "entirely: no entry evaluation, and no exit management for {Open} open position(s). " +
                "Exchange-side OCO still protects them. See the [Price] warning above for the venue " +
                "error.",
                opts.Symbol, opts.Exchange, openTrades.Count);

            foreach (var strat in opts.ActiveStrategies)
                await SafeRecordAsync(
                    configRepo.RecordVerdictAsync(
                        strat, opts.Symbol,
                        "NO_PRICE",
                        $"No price available for {opts.Symbol} from {opts.Exchange}. The cycle " +
                        $"was skipped, so nothing was evaluated and {openTrades.Count} open " +
                        "position(s) went unmanaged this pass; the exchange OCO is protecting them.",
                        0, ct),
                    "no-price verdict");

            return;
        }

        // ── Exits ─────────────────────────────────────────────────────────────
        foreach (var trade in openTrades)
            await ManageExitAsync(trade, price, opts, clockTrusted, ct);

        // ── Entries ───────────────────────────────────────────────────────────
        // The daily cap (UTC day) stops entries only; open positions still need exits.
        var entriesToday = accountTrades.Count(t => t.OpenedAt.Date == DateTime.UtcNow.Date);

        if (opts.MaxEntriesPerDay > 0 && entriesToday >= opts.MaxEntriesPerDay)
        {
            log.LogInformation(
                "[TradingBot] {Count} entries already opened today, at the {Max} limit. No further " +
                "entries until 00:00 UTC; open positions are still managed.",
                entriesToday, opts.MaxEntriesPerDay);

            await SafeRecordAsync(
                configRepo.RecordEntryRefusalAsync(
                    $"daily entry cap reached ({entriesToday}/{opts.MaxEntriesPerDay})", ct),
                "entry cap refusal");

            return;
        }

        foreach (var strat in opts.ActiveStrategies)
            await TryEnterAsync(strat, opts, price, accountTrades, closedTrades, ct);
    }

    /// <summary>Asks the strategy whether to close one position, and closes it if so.</summary>
    private async Task ManageExitAsync(
        BotTrade trade, decimal price, BotOptions opts, bool clockTrusted, CancellationToken ct)
    {
        var decision = strategy.EvaluateExit(trade, price, opts, clockTrusted);
        if (!decision.ShouldExit) return;

        log.LogInformation("[TradingBot] Closing trade {Id} at ${Price} reason={Reason}",
            trade.Id, price, decision.Reason);

        try
        {
            var closed = await orderEngine.CloseTradeAsync(trade, price, decision.Reason!, ct);

            // A partial fill returns the trade still OPEN.
            if (closed.Status is "CLOSED" or "STOPPED")
            {
                state.RemoveOpenTrade(trade.Id);
                state.RecordClose(closed.PnlUsd ?? 0m);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex,
                "[TradingBot] Exit for trade {Id} failed ({Reason}). The position is still " +
                "open and will be retried next cycle.", trade.Id, decision.Reason);
        }
    }

    /// <summary>One strategy's entry attempt for this cycle; refusals never stamp the cooldown.</summary>
    private async Task TryEnterAsync(
        string strat, BotOptions opts, decimal price,
        IReadOnlyList<BotTrade> accountTrades, IReadOnlyList<BotTrade> closedTrades,
        CancellationToken ct)
    {
        // Live state, not the cycle-start snapshot: the exit pass may have changed it.
        var stratTrades = state.GetOpenTrades()
            .Where(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
            .Where(t => string.Equals(t.Strategy, strat, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (stratTrades.Count >= opts.MaxOpenTradesPerStrategy) return;

        if (state.GetLastEntryAt(strat) is { } lastEntry
            && (DateTime.UtcNow - lastEntry).TotalSeconds < opts.CooldownSeconds)
            return;

        var decision = await strategy.ShouldEnterAsync(strat, opts, price, ct);

        await SafeRecordAsync(
            configRepo.RecordVerdictAsync(
                strat, opts.Symbol,
                decision.Flow?.AbstainCode is { Length: > 0 } code
                    ? code
                    : decision.Pass ? "ACTIONABLE" : "NO_FLOW_VERDICT",
                decision.Rationale ?? "(no rationale)",
                decision.Flow?.Venues ?? 0,
                ct),
            "verdict");

        if (!decision.Pass)
        {
            // Kept for research only: the outcomes show whether the filter was right to refuse.
            if (decision.Flow is { IsFilteredSignal: true })
                await SafeSignalAsync(opts, strat, decision, price);
            return;
        }

        // Recorded before any limit is checked, so refused signals are counted too.
        var signalId = await SafeSignalAsync(opts, strat, decision, price);

        if (await RefusedByLimitsAsync(strat, decision, opts, stratTrades, accountTrades, closedTrades, ct))
            return;

        // On HV the side is the flow's sign, so flipping sides means the flow turned over.
        var lastHv = EntryPaths.IsHighVolume(decision.Flow?.EntryPath) ? LastHighVolumeTrade(accountTrades) : null;
        var isReversal = lastHv is not null
            && !string.Equals(lastHv.Side, decision.Side, StringComparison.OrdinalIgnoreCase);

        log.LogInformation("[TradingBot] Opening {Strat} ({Side}) position {Num}/{Max} for {Symbol}{Rationale}",
            strat, decision.Side, stratTrades.Count + 1, opts.MaxOpenTradesPerStrategy, opts.Symbol,
            decision.Rationale != null ? $" [{decision.Rationale}]" : "");

        try
        {
            var trade = await orderEngine.OpenPositionAsync(
                opts.Symbol, strat, decision.Side, price, opts.CapitalUsd, decision.Geometry,
                isReversal ? EntryPaths.HighVolumeReversal : decision.Flow?.EntryPath, ct);

            state.AddOpenTrade(trade);
            state.SetLastEntryAt(strat, DateTime.UtcNow);

            await RecordOpenedAsync(trade, strat, decision, signalId, opts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unfilled maker entry is an expected cost, so only a warning.
            if (ex is MakerEntryNotFilledException)
                log.LogWarning("[TradingBot] Entry for {Strat} ({Side}) did not fill: {Message}",
                    strat, decision.Side, ex.Message);
            else
                log.LogError(ex, "[TradingBot] Entry for {Strat} ({Side}) was not placed: {Message}",
                    strat, decision.Side, ex.Message);

            await SafeRecordAsync(
                configRepo.RecordEntryRefusalAsync($"{strat} {decision.Side}: {ex.Message}", ct),
                "entry refusal");
        }
    }

    /// <summary>
    /// Per-side cap, stop-out block, same-side loss block, HV concurrency cap and HV target
    /// lock. True, after recording why, when one refuses.
    /// </summary>
    private async Task<bool> RefusedByLimitsAsync(
        string strat, EntryDecision decision, BotOptions opts,
        IReadOnlyList<BotTrade> stratTrades, IReadOnlyList<BotTrade> accountTrades,
        IReadOnlyList<BotTrade> closedTrades, CancellationToken ct)
    {
        var side = decision.Side;

        var sameSide = stratTrades.Count(t => string.Equals(t.Side, side, StringComparison.OrdinalIgnoreCase));
        if (opts.MaxOpenPerSide > 0 && sameSide >= opts.MaxOpenPerSide)
        {
            log.LogInformation(
                "[TradingBot] {Strat} signalled {Side} but {Count} position(s) on that side are " +
                "already open, at the {Max} per-side limit. Holding for the opposite side.",
                strat, side, sameSide, opts.MaxOpenPerSide);

            return await RefuseAsync(
                $"{strat} {side} blocked: {sameSide} {side} already open (max {opts.MaxOpenPerSide}/side)",
                "per-side refusal", ct);
        }

        if (opts.StopLossBlockMinutes > 0)
        {
            var lastStop = closedTrades
                .Where(t => string.Equals(t.Strategy, strat, StringComparison.OrdinalIgnoreCase))
                .Where(t => IsStopExit(t.CloseReason))
                .Select(t => t.ClosedAt ?? t.OpenedAt)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();

            var sinceStop = DateTime.UtcNow - lastStop;

            if (lastStop > DateTime.MinValue && sinceStop.TotalMinutes < opts.StopLossBlockMinutes)
            {
                log.LogInformation(
                    "[TradingBot] {Strat} signalled {Side} but its last stop-out was {Mins:F0} min " +
                    "ago, inside the {Block} min block after a stop.",
                    strat, side, sinceStop.TotalMinutes, opts.StopLossBlockMinutes);

                return await RefuseAsync(
                    $"{strat} {side} blocked: stopped out {sinceStop.TotalMinutes:F0} min ago " +
                    $"(block {opts.StopLossBlockMinutes} min after a stop)",
                    "stop-out block refusal", ct);
            }
        }

        if (opts.SameSideLossBlockMinutes > 0)
        {
            var lastLoss = closedTrades
                .Where(t => string.Equals(t.Side, side, StringComparison.OrdinalIgnoreCase))
                .Where(t => (t.PnlUsd ?? 0m) <= 0m)
                .Select(t => t.ClosedAt ?? t.OpenedAt)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();

            var sinceLoss = DateTime.UtcNow - lastLoss;

            if (lastLoss > DateTime.MinValue && sinceLoss.TotalMinutes < opts.SameSideLossBlockMinutes)
            {
                log.LogInformation(
                    "[TradingBot] {Strat} signalled {Side} but the last {Side} trade lost {Mins:F0} " +
                    "min ago, inside the {Block} min same-side block.",
                    strat, side, side, sinceLoss.TotalMinutes, opts.SameSideLossBlockMinutes);

                return await RefuseAsync(
                    $"{strat} {side} blocked: last {side} trade lost {sinceLoss.TotalMinutes:F0} min " +
                    $"ago (block {opts.SameSideLossBlockMinutes} min)",
                    "same-side loss block refusal", ct);
            }
        }

        if (!EntryPaths.IsHighVolume(decision.Flow?.EntryPath)) return false;

        // HV buckets cluster, and both sides of one event can qualify.
        var openHighVolume = stratTrades.Count(t => EntryPaths.IsHighVolume(t.EntryPath));
        if (opts.MaxOpenHighVolume > 0 && openHighVolume >= opts.MaxOpenHighVolume)
        {
            log.LogInformation(
                "[TradingBot] {Strat} signalled {Side} on HV but {Count} such position(s) " +
                "are already open, at the {Max} limit.",
                strat, side, openHighVolume, opts.MaxOpenHighVolume);

            return await RefuseAsync(
                $"{strat} {side} blocked: {openHighVolume} high-volume position(s) already open " +
                $"(max {opts.MaxOpenHighVolume})",
                "high-volume concurrency refusal", ct);
        }

        // After a target exit the same side is locked until the flow turns over, or for
        // HighVolumeTpLockMinutes (0 = no expiry).
        var lastHv = LastHighVolumeTrade(accountTrades);
        var tookTarget = lastHv?.CloseReason is "TP" or "EXCHANGE_TP";
        var lockAgeMinutes = lastHv?.ClosedAt is { } closedAt ? (DateTime.UtcNow - closedAt).TotalMinutes : 0.0;
        var lockLive = opts.HighVolumeTpLockMinutes <= 0 || lockAgeMinutes < opts.HighVolumeTpLockMinutes;

        if (tookTarget && lockLive && string.Equals(lastHv!.Side, side, StringComparison.OrdinalIgnoreCase))
        {
            log.LogInformation(
                "[TradingBot] {Strat} signalled {Side} on HV, but trade {LastId} took its " +
                "target on {Side} {Mins:F0} min ago and the flow has not turned over since.",
                strat, side, lastHv.Id, side, lockAgeMinutes);

            return await RefuseAsync(
                $"{strat} {side} blocked: trade {lastHv.Id} took target on {side} " +
                $"{lockAgeMinutes:F0} min ago; re-entry needs the flow to reverse",
                "high-volume target-lock refusal", ct);
        }

        return false;
    }

    /// <summary>A close at the stop, by the bot or the exchange OCO; manual and time exits are not.</summary>
    private static bool IsStopExit(string? closeReason) => closeReason is "SL" or "EXCHANGE_SL";

    private static BotTrade? LastHighVolumeTrade(IReadOnlyList<BotTrade> accountTrades) =>
        accountTrades
            .Where(t => EntryPaths.IsHighVolume(t.EntryPath))
            .OrderByDescending(t => t.OpenedAt)
            .FirstOrDefault();

    private async Task<bool> RefuseAsync(string reason, string what, CancellationToken ct)
    {
        await SafeRecordAsync(configRepo.RecordEntryRefusalAsync(reason, ct), what);
        return true;
    }

    /// <summary>Post-fill bookkeeping: signal link, sizing, evidence and fill-rebased exit levels.</summary>
    private async Task RecordOpenedAsync(
        BotTrade trade, string strat, EntryDecision decision, long? signalId,
        BotOptions opts, CancellationToken ct)
    {
        if (signalId is { } takenId)
            await SafeRecordAsync(signals.AttachTradeAsync(takenId, trade.Id, ct), "signal to trade link");

        await SafeRecordAsync(
            configRepo.RecordSizingNoteAsync(
                $"{trade.Quantity} {opts.Symbol} @ ${trade.EntryPrice} " +
                $"= ${trade.NotionalUsd:F2} ({strat} {decision.Side})", ct),
            "sizing note");

        await SafeRecordAsync(
            repo.RecordEntryEvidenceAsync(trade.Id, decision.Rationale, ct),
            "entry evidence");

        if (decision.Geometry is not { } signalGeometry) return;

        // Exit evaluation reads these levels, so a failed write is critical, not swallowed.
        var geometry = signalGeometry.RebaseTo(trade.EntryPrice, decision.Side);

        try
        {
            await repo.RecordEntryGeometryAsync(
                trade.Id, geometry.StopPrice, geometry.TargetPrice, (decimal)geometry.AtrPctUsed, ct);

            trade.StopPrice   = geometry.StopPrice;
            trade.TargetPrice = geometry.TargetPrice;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogCritical(ex,
                "[TradingBot] Trade {Id} is OPEN but its stop ({Stop}) and target ({Target}) could " +
                "not be persisted. The bot will manage it with the configured {Sl:P2}/{Tp:P2} " +
                "instead, which is not what this entry was sized against. Set the levels by hand " +
                "or close it.",
                trade.Id, geometry.StopPrice, geometry.TargetPrice, opts.StopLossPct, opts.TakeProfitPct);
        }
    }

    /// <summary>Awaits a bookkeeping write and logs, never throws, on failure.</summary>
    private async Task SafeRecordAsync(Task write, string what)
    {
        try
        {
            await write;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "[TradingBot] Could not persist {What}.", what);
        }
    }

    /// <summary>Records an actionable signal; returns its id, or null if the write failed.</summary>
    private async Task<long?> SafeSignalAsync(
        BotOptions opts, string strategyName, EntryDecision decision, decimal price)
    {
        if (decision.Flow is not { Side: { } side } flow || decision.Geometry is not { } geometry)
            return null;

        try
        {
            var now = DateTime.UtcNow;

            return await signals.RecordSignalAsync(new SignalRecord(
                Symbol:      opts.Symbol,
                Side:        side,
                Strategy:    strategyName,
                BucketStart: SignalOutcomeRepository.BucketOf(now),
                SignalAt:    now,
                Flow:        flow,
                Geometry:    geometry,
                SignalPrice: price));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "[TradingBot] Could not record the signal for research.");
            return null;
        }
    }
}
