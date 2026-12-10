using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;

namespace CryptoDecision.BotService.Bot;

/// <summary>
/// The trading loop for one account. Polls this account's bot_config row for
/// start/stop and writes its heartbeat and stats back there, so they survive a restart.
/// Start with <c>UPDATE bot_config SET enabled = true WHERE id = &lt;account&gt;;</c>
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
    // The "no bot_config row" warning is logged once, then reset when a row appears.
    private bool _warnedMissingConfig;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation(
            "[TradingBot] Worker Service started for {Account}. Polling its bot_config row for commands...",
            account);

        // Seed stats from this symbol and execution mode only, so paper results never
        // blend into a live P&L figure.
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
                    // Idle is correct here but looks like a fault, so say why once.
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
                    // A configuration that cannot profit arithmetically does not start.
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

                // Every cycle gets a deadline, so one await that never completes cannot
                // stop the loop while the process stays healthy. Half the liveness
                // window, so the loop recovers before the health check calls it dead.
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

                    // cycleCts is cancelled only by the budget (shutdown is filtered out
                    // above), so its state tells a blown budget from a call that hit its
                    // own timeout, e.g. an HttpClient timeout.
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
                        // Worded so it cannot be grepped as the budget error above.
                        log.LogWarning(
                            "[TradingBot] A call inside the evaluation cycle cancelled itself after " +
                            "{Elapsed:F0}s; the {Budget} cycle deadline was NOT reached. Usually an " +
                            "exchange or model client hitting its own timeout. This cycle is lost, " +
                            "the next one runs normally, and it is not a cycle-budget problem.",
                            elapsed, cycleBudget);
                    }
                }
                finally
                {
                    // In finally: the heartbeat means "the worker is alive", and a cycle
                    // can return early for perfectly normal reasons.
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

    /// <summary>
    /// Adopts every position the database still shows as open. Fatal on failure: a bot
    /// that cannot see its open positions must not start opening new ones.
    /// </summary>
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

        // Seeded from closed trades too: the box restarts daily, and seeding from open
        // positions alone would let every restart skip a cooldown measured in hours.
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

    /// <summary>
    /// Settles positions the venue closed on its own (an OCO that fired between cycles or
    /// while the bot was down) and returns the ones still open. Runs before exits, so no
    /// exit is attempted on a position that no longer exists.
    /// </summary>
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
                // Unknown means still ours: treating an unreachable exchange as "closed"
                // would drop a real holding from management.
                log.LogWarning(ex,
                    "[TradingBot] Could not reconcile trade {Id} with the exchange; " +
                    "treating it as still open.", trade.Id);
                stillOpen.Add(trade);
            }
        }

        return stillOpen;
    }

    /// <summary>
    /// Refuses to start on a configuration that cannot honour its execution mode or cannot
    /// make money. The row stays enabled, so this re-runs every 30 seconds and the bot
    /// starts on its own once the setup is fixed.
    /// </summary>
    private bool PassesRiskGate(BotOptions opts)
    {
        // Checked first: live trading silently falling back to simulation would report
        // fictional P&L as real.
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

        // Each strategy is judged on the geometry it will actually place, not on
        // bot_config's take_profit_pct/stop_loss_pct.
        var blocked = false;

        if (opts.ActiveStrategies.Count == 0)
            log.LogWarning(
                "[Risk] bot_config.active_strategies is empty, so nothing was assessed and nothing " +
                "will trade. The loop will run, the heartbeat will look healthy, and no entry will " +
                "ever be evaluated.");

        foreach (var strat in opts.ActiveStrategies)
        {
            var geometry = strategy.DescribeRisk(strat, opts);

            if (geometry is null)
                log.LogWarning(
                    "[Risk] {Strategy} states no exit geometry, so it is judged on bot_config's " +
                    "{Tp:P2}/{Sl:P2} — which is only correct if that is genuinely what it exits on.",
                    strat, opts.TakeProfitPct, opts.StopLossPct);

            var assessment = RiskEngine.Validate(
                opts,
                RiskEngine.DefaultRoundTripFeeRate,
                geometry,
                okxOptions.Leverage);

            var profile = assessment.Expectancy;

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

        // A gap between cycles far outside the expected interval means the wall clock
        // jumped (e.g. a host resuming from suspend). Clock-based exits are suspended for
        // the cycle. The first cycle after start has no previous stamp and is trusted.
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
        // Judged on this symbol and execution mode only: paper profits must not offset
        // real losses, and a paper losing streak must not halt a live bot.
        var mode     = opts.PaperMode ? "PAPER" : "LIVE";
        var todayPnl = await repo.GetTodayPnlAsync(opts.Symbol, mode, ct);

        var accountTrades = (await repo.GetRecentTradesAsync(500, ct))
            .Where(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
            .Where(t => string.Equals(t.Mode, mode, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var closedTrades = accountTrades
            .Where(t => t.Status is "CLOSED" or "STOPPED")
            .ToList();

        var breach = RiskEngine.CheckCircuitBreakers(
            closedTrades, opts, todayPnl, opts.MaxConsecutiveLosses);
        if (breach is not null)
        {
            // The halt must be written to bot_config: an in-memory stop alone is undone by
            // the next poll (enabled is still true), and it must also survive a restart.
            log.LogError(
                "[TradingBot] Circuit breaker {Code} tripped: {Message} Disabling the bot in " +
                "bot_config — it will NOT restart on its own. Review the trades, then re-arm " +
                "with: UPDATE bot_config SET enabled = true WHERE id = {Account};",
                breach.Code, breach.Message, account.Id);

            try
            {
                await configRepo.StopBotAsync(ct);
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

        // Only positions in the symbol we have a price for are managed. Applying this
        // cycle's price to another instrument would fire exits on meaningless numbers.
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

        // No price skips the whole cycle, including exit management, so say so and record
        // it. The exchange-side OCO still protects open positions.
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
                        0.0, 0, 0, ct),
                    "no-price verdict");

            return;
        }

        // ── Exits ─────────────────────────────────────────────────────────────
        foreach (var trade in openTrades)
            await ManageExitAsync(trade, price, opts, clockTrusted, ct);

        // ── Entries ───────────────────────────────────────────────────────────

        // The daily cap stops entries, not the bot: open positions still need exits.
        // By UTC day, matching the daily loss limit.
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
        var decision = await strategy.EvaluateExitAsync(trade, price, opts, clockTrusted, ct);
        if (!decision.ShouldExit) return;

        log.LogInformation("[TradingBot] Closing trade {Id} at ${Price} reason={Reason}",
            trade.Id, price, decision.Reason);

        try
        {
            var closed = await orderEngine.CloseTradeAsync(trade, price, decision.Reason!, ct);

            // A partial fill returns the trade still OPEN with the remainder, so the status
            // decides, not the fact that the call returned.
            if (closed.Status is "CLOSED" or "STOPPED")
            {
                state.RemoveOpenTrade(trade.Id);
                state.RecordClose(closed.PnlUsd ?? 0m);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The trade stays in state so the next cycle retries the exit.
            log.LogError(ex,
                "[TradingBot] Exit for trade {Id} failed ({Reason}). The position is still " +
                "open and will be retried next cycle.", trade.Id, decision.Reason);
        }
    }

    /// <summary>
    /// One strategy's entry for this cycle: position and cooldown limits, the strategy's
    /// verdict, the per-side and news-print limits, then the order. Every refusal is
    /// recorded with its reason; none of them stamps the cooldown.
    /// </summary>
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

        // Persisted every cycle so the current state is one query away; the strategy log
        // is throttled.
        await SafeRecordAsync(
            configRepo.RecordVerdictAsync(
                strat, opts.Symbol,
                decision.Flow?.AbstainCode is { Length: > 0 } code
                    ? code
                    : decision.Pass ? "ACTIONABLE" : "NO_FLOW_VERDICT",
                decision.Rationale ?? "(no rationale)",
                decision.Flow?.AggregateZ ?? 0.0,
                decision.Flow?.AgreeingVenues ?? 0,
                decision.Flow?.ParticipatingVenues ?? 0,
                ct),
            "verdict");

        if (!decision.Pass) return;

        // Recorded before any limit is checked, so refused signals are counted too.
        var signalId = await SafeSignalAsync(opts, strat, decision, price);

        if (await RefusedByLimitsAsync(strat, decision, opts, stratTrades, accountTrades, closedTrades, ct))
            return;

        // On the news-print path the side is the sign of the flow, so an entry on the
        // opposite side to the previous one is the flow turning over.
        var lastHv = EntryPaths.IsWaiver(decision.Flow?.EntryPath) ? LastNewsPrint(accountTrades) : null;
        var isReversal = lastHv is not null
            && !string.Equals(lastHv.Side, decision.Side, StringComparison.OrdinalIgnoreCase);

        log.LogInformation("[TradingBot] Opening {Strat} ({Side}) position {Num}/{Max} for {Symbol}{Rationale}",
            strat, decision.Side, stratTrades.Count + 1, opts.MaxOpenTradesPerStrategy, opts.Symbol,
            decision.Rationale != null ? $" [{decision.Rationale}]" : "");

        try
        {
            // Geometry goes into the engine because the exchange-side OCO is armed inside it.
            // The entry path is written on the INSERT so the row never exists without it.
            var trade = await orderEngine.OpenPositionAsync(
                opts.Symbol, strat, decision.Side, price, opts.CapitalUsd, ct,
                decision.Geometry,
                isReversal ? EntryPaths.HighVolumeReversal : decision.Flow?.EntryPath);

            state.AddOpenTrade(trade);
            state.SetLastEntryAt(strat, DateTime.UtcNow);

            await RecordOpenedAsync(trade, strat, decision, signalId, opts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A refused entry is normal live. No cooldown stamp, since nothing opened. An
            // unfilled maker entry is expected, so it is a warning, not an error.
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
    /// The limits an actionable signal must still clear, in order: one position per side,
    /// no entry soon after a stop-out, no same-side re-entry soon after a loss, the
    /// news-print concurrency cap, and the
    /// news-print target lock. Returns true, after recording why, when one refuses.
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

        if (!EntryPaths.IsWaiver(decision.Flow?.EntryPath)) return false;

        // News-print qualifying buckets cluster, and both sides of one event can qualify.
        // Only rows that positively carry a news-print path count.
        var openHighVolume = stratTrades.Count(t => EntryPaths.IsWaiver(t.EntryPath));
        if (opts.MaxOpenHighVolume > 0 && openHighVolume >= opts.MaxOpenHighVolume)
        {
            log.LogInformation(
                "[TradingBot] {Strat} signalled {Side} on a news print but {Count} such position(s) " +
                "are already open, at the {Max} limit.",
                strat, side, openHighVolume, opts.MaxOpenHighVolume);

            return await RefuseAsync(
                $"{strat} {side} blocked: {openHighVolume} high-volume position(s) already open " +
                $"(max {opts.MaxOpenHighVolume})",
                "high-volume concurrency refusal", ct);
        }

        // After a target exit the same side is locked until the flow turns over;
        // HighVolumeTpLockMinutes only stops that lock lasting forever (0 = never expires).
        var lastHv = LastNewsPrint(accountTrades);
        var tookTarget = lastHv?.CloseReason is "TP" or "EXCHANGE_TP";
        var lockAgeMinutes = lastHv?.ClosedAt is { } closedAt ? (DateTime.UtcNow - closedAt).TotalMinutes : 0.0;
        var lockLive = opts.HighVolumeTpLockMinutes <= 0 || lockAgeMinutes < opts.HighVolumeTpLockMinutes;

        if (tookTarget && lockLive && string.Equals(lastHv!.Side, side, StringComparison.OrdinalIgnoreCase))
        {
            log.LogInformation(
                "[TradingBot] {Strat} signalled {Side} on a news print, but trade {LastId} took its " +
                "target on {Side} {Mins:F0} min ago and the flow has not turned over since.",
                strat, side, lastHv.Id, side, lockAgeMinutes);

            return await RefuseAsync(
                $"{strat} {side} blocked: trade {lastHv.Id} took target on {side} " +
                $"{lockAgeMinutes:F0} min ago; re-entry needs the flow to reverse",
                "high-volume target-lock refusal", ct);
        }

        return false;
    }

    /// <summary>
    /// A close at the stop: the bot's own SL exit, or the exchange OCO closing at a loss.
    /// Manual closes (RECONCILE_EXTERNAL) and time exits are not stops.
    /// </summary>
    internal static bool IsStopExit(string? closeReason) => closeReason is "SL" or "EXCHANGE_SL";

    private static BotTrade? LastNewsPrint(IReadOnlyList<BotTrade> accountTrades) =>
        accountTrades
            .Where(t => EntryPaths.IsWaiver(t.EntryPath))
            .OrderByDescending(t => t.OpenedAt)
            .FirstOrDefault();

    private async Task<bool> RefuseAsync(string reason, string what, CancellationToken ct)
    {
        await SafeRecordAsync(configRepo.RecordEntryRefusalAsync(reason, ct), what);
        return true;
    }

    /// <summary>
    /// Bookkeeping after a fill: links the signal, records the sizing and the evidence, and
    /// persists the exit levels re-anchored onto the real fill price.
    /// </summary>
    private async Task RecordOpenedAsync(
        BotTrade trade, string strat, EntryDecision decision, long? signalId,
        BotOptions opts, CancellationToken ct)
    {
        if (signalId is { } takenId)
            await SafeRecordAsync(signals.AttachTradeAsync(takenId, trade.Id, ct), "signal to trade link");

        // What sizing produced after the venue lot grid.
        await SafeRecordAsync(
            configRepo.RecordSizingNoteAsync(
                $"{trade.Quantity} {opts.Symbol} @ ${trade.EntryPrice} " +
                $"= ${trade.NotionalUsd:F2} ({strat} {decision.Side})", ct),
            "sizing note");

        await SafeRecordAsync(
            repo.RecordEntryEvidenceAsync(trade.Id, decision.Composite, decision.Rationale, ct),
            "entry evidence");

        if (decision.Geometry is not { } signalGeometry) return;

        // The exit levels are what exit evaluation reads, so a failed write is escalated
        // rather than swallowed. The distances are the decision; the prices follow the fill.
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

    /// <summary>
    /// Awaits a bookkeeping write and swallows its failure. These writes make behaviour
    /// visible and are never worth stopping trading over — and inside a catch block an
    /// escaping exception would replace the real refusal reason.
    /// </summary>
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

    /// <summary>
    /// Records an actionable signal and returns its row id, or null if it could not be
    /// written. A research write must never refuse an entry.
    /// </summary>
    private async Task<long?> SafeSignalAsync(
        BotOptions opts, string strategyName, EntryDecision decision, decimal price)
    {
        if (decision.Flow is not { } flow || decision.Geometry is not { } geometry)
            return null;

        try
        {
            var now = DateTime.UtcNow;

            return await signals.RecordSignalAsync(new SignalRecord(
                Symbol:      opts.Symbol,
                Side:        decision.Side,
                Strategy:    strategyName,
                // The bucket is the identity of a decision: the evidence cannot change
                // until the next bar closes.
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
