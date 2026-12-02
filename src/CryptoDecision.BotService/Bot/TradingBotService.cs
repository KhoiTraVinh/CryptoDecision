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
                "Capital ${Capital}, {Pct:P0} per position, up to {Max} positions per strategy.",
                opts.Exchange, opts.CapitalUsd, opts.PositionPctOfCapital, opts.MaxOpenTradesPerStrategy);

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
        var mode         = opts.PaperMode ? "PAPER" : "LIVE";
        var todayPnl     = await repo.GetTodayPnlAsync(opts.Symbol, mode, ct);

        var accountTrades = (await repo.GetRecentTradesAsync(500, ct))
            .Where(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
            .Where(t => string.Equals(t.Mode, mode, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var closedTrades = accountTrades
            .Where(t => t.Status is "CLOSED" or "STOPPED")
            .ToList();

        // By UTC day, matching the daily loss limit.
        var entriesToday = accountTrades
            .Count(t => t.OpenedAt.Date == DateTime.UtcNow.Date);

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
        // it against every strategy. The exchange-side OCO still protects open positions.
        if (currentPrice is null)
        {
            var openCount = openTrades.Count;

            log.LogError(
                "[TradingBot] No price for {Symbol} from {Exchange}, so this cycle is skipped " +
                "entirely: no entry evaluation, and no exit management for {Open} open position(s). " +
                "Exchange-side OCO still protects them. See the [Price] warning above for the venue " +
                "error.",
                opts.Symbol, opts.Exchange, openCount);

            foreach (var strat in opts.ActiveStrategies)
                await SafeRecordAsync(
                    configRepo.RecordVerdictAsync(
                        strat, opts.Symbol,
                        "NO_PRICE",
                        $"No price available for {opts.Symbol} from {opts.Exchange}. The cycle " +
                        $"was skipped, so nothing was evaluated and {openCount} open position(s) " +
                        "went unmanaged this pass; the exchange OCO is what is protecting them.",
                        0.0, 0, 0, ct),
                    "no-price verdict");

            return;
        }

        // Peak price feeds the dynamic widening and the ratchet.
        foreach (var trade in openTrades)
        {
            var newPeak = trade.Side == "SHORT"
                ? Math.Min(currentPrice.Value, trade.PeakPrice ?? trade.EntryPrice)
                : Math.Max(currentPrice.Value, trade.PeakPrice ?? trade.EntryPrice);

            if (trade.PeakPrice != newPeak)
            {
                trade.PeakPrice = newPeak;
                await repo.UpdatePeakPriceAsync(trade.Id, newPeak, ct);
            }
        }

        // ── Exits ─────────────────────────────────────────────────────────────
        // While a news-print (high-volume) position is open, positions of every OTHER
        // strategy are closed as HV_REGIME and those strategies open nothing until it
        // closes. Keyed on the strategy holding the position, never on a strategy name.
        // Disable live with bot_config.suspend_on_high_volume = false.
        var hvHolder = opts.SuspendOnHighVolume
            ? openTrades.FirstOrDefault(t => EntryPaths.IsWaiver(t.EntryPath))
            : null;

        foreach (var trade in openTrades)
        {
            var suspended = hvHolder is not null
                && !string.Equals(trade.Strategy, hvHolder.Strategy, StringComparison.OrdinalIgnoreCase);

            ExitDecision decision;

            if (suspended)
            {
                var raw = (currentPrice.Value - trade.EntryPrice) / trade.EntryPrice;

                decision = new ExitDecision(
                    true, "HV_REGIME", currentPrice.Value,
                    trade.Side == "SHORT" ? -raw : raw);

                log.LogInformation(
                    "[TradingBot] Trade {Id} ({Strat} {Side}) is closed as HV_REGIME: trade {HvId} " +
                    "is open on {HvStrat} through the high-volume waiver, and a >=$20M bucket is a " +
                    "4.2x-volatility state this rule is not built for. It opens nothing further " +
                    "until trade {HvId} closes.",
                    trade.Id, trade.Strategy, trade.Side, hvHolder!.Id, hvHolder.Strategy, hvHolder.Id);
            }
            else
            {
                decision = await strategy.EvaluateExitAsync(trade, currentPrice.Value, opts, clockTrusted, ct);
            }

            // Persist where the dynamic widening has the barriers, for an operator to read.
            // Written only on change and never read back as an input.
            if (decision.DynamicStopPrice   != trade.DynamicStopPrice ||
                decision.DynamicTargetPrice != trade.DynamicTargetPrice)
            {
                trade.DynamicStopPrice   = decision.DynamicStopPrice;
                trade.DynamicTargetPrice = decision.DynamicTargetPrice;

                await SafeRecordAsync(
                    repo.UpdateDynamicLevelsAsync(
                        trade.Id, decision.DynamicStopPrice, decision.DynamicTargetPrice, ct),
                    "dynamic exit levels");
            }

            if (decision.ShouldExit)
            {
                log.LogInformation("[TradingBot] Closing trade {Id} at ${Price} reason={Reason}",
                    trade.Id, currentPrice, decision.Reason);

                try
                {
                    var closed = await orderEngine.CloseTradeAsync(trade, currentPrice.Value, decision.Reason!, ct);

                    // A partial fill returns the trade still OPEN with the remainder, so
                    // the status decides, not the fact that the call returned.
                    if (closed.Status == "CLOSED" || closed.Status == "STOPPED")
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
        }

        // ── Entries ───────────────────────────────────────────────────────────

        // The daily cap stops entries, not the bot: open positions still need exits.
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

        // Ceiling across all strategies. Counted from live state, since the exit loop above
        // may already have closed positions. Slots are first come, first served.
        if (opts.MaxOpenTotal > 0)
        {
            var openTotal = state.GetOpenTrades()
                .Count(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase));

            if (openTotal >= opts.MaxOpenTotal)
            {
                log.LogInformation(
                    "[TradingBot] {Count} position(s) open across all strategies, at the {Max} " +
                    "limit. No further entries from any strategy until one closes; open positions " +
                    "are still managed.",
                    openTotal, opts.MaxOpenTotal);

                await SafeRecordAsync(
                    configRepo.RecordEntryRefusalAsync(
                        $"account position limit reached ({openTotal}/{opts.MaxOpenTotal} open " +
                        "across all strategies)", ct),
                    "account position limit refusal");

                return;
            }
        }

        foreach (var strat in opts.ActiveStrategies)
        {
            // All counts below read live state, not the cycle-start snapshot: the exit loop
            // and earlier strategies in this loop may have changed it.
            if (opts.SuspendOnHighVolume)
            {
                var hvLive = state.GetOpenTrades().FirstOrDefault(t =>
                    string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase)
                    && EntryPaths.IsWaiver(t.EntryPath));

                if (hvLive is not null
                    && !string.Equals(strat, hvLive.Strategy, StringComparison.OrdinalIgnoreCase))
                {
                    log.LogInformation(
                        "[TradingBot] {Strat} is suspended: trade {HvId} is open on {HvStrat} " +
                        "through the high-volume waiver. No entry until it closes.",
                        strat, hvLive.Id, hvLive.Strategy);

                    await SafeRecordAsync(
                        configRepo.RecordEntryRefusalAsync(
                            $"HV_REGIME_BLOCK: {strat} is suspended while trade {hvLive.Id} is open " +
                            $"on {hvLive.Strategy} through the $20M high-volume waiver. A bucket that " +
                            "size is a 4.2x-volatility state and only the rule that detected it trades " +
                            "in it (H26).", ct),
                        "high-volume suspension refusal");

                    continue;
                }
            }

            var stratTrades = state.GetOpenTrades()
                .Where(t => string.Equals(t.Symbol, opts.Symbol, StringComparison.OrdinalIgnoreCase))
                .Where(t => string.Equals(t.Strategy, strat, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (stratTrades.Count < opts.MaxOpenTradesPerStrategy)
            {
                bool cooldownOk = true;
                var lastEntry = state.GetLastEntryAt(strat);
                if (lastEntry.HasValue)
                {
                    var elapsed = DateTime.UtcNow - lastEntry.Value;
                    if (elapsed.TotalSeconds < opts.CooldownSeconds) cooldownOk = false;
                }

                if (cooldownOk)
                {
                    var decision = await strategy.ShouldEnterAsync(strat, opts, stratTrades, currentPrice.Value, ct);

                    // Persisted every cycle so the current state is one query away; the
                    // strategy's own log is throttled.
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

                    if (decision.Pass)
                    {
                        // Recorded before any limit is checked, so refused signals are
                        // counted too. One row per 15-minute bucket.
                        var signalId = await SafeSignalAsync(
                            opts, strat, decision, currentPrice.Value);

                        // The limits below are refusals, not entries, so none of them
                        // stamps the cooldown.

                        // One position per side.
                        var sameSide = stratTrades.Count(t =>
                            string.Equals(t.Side, decision.Side, StringComparison.OrdinalIgnoreCase));

                        if (opts.MaxOpenPerSide > 0 && sameSide >= opts.MaxOpenPerSide)
                        {
                            log.LogInformation(
                                "[TradingBot] {Strat} signalled {Side} but {Count} position(s) on that " +
                                "side are already open, at the {Max} per-side limit. Holding for the " +
                                "opposite side. ({Total}/{MaxTotal} positions open overall.)",
                                strat, decision.Side, sameSide, opts.MaxOpenPerSide,
                                stratTrades.Count, opts.MaxOpenTradesPerStrategy);

                            await SafeRecordAsync(
                                configRepo.RecordEntryRefusalAsync(
                                    $"{strat} {decision.Side} blocked: {sameSide} {decision.Side} " +
                                    $"already open (max {opts.MaxOpenPerSide}/side)", ct),
                                "per-side refusal");

                            continue;
                        }

                        // Don't re-enter a side within SameSideLossBlockMinutes of a loss on it.
                        if (opts.SameSideLossBlockMinutes > 0)
                        {
                            var sinceLoss = closedTrades
                                .Where(t => string.Equals(t.Side, decision.Side, StringComparison.OrdinalIgnoreCase))
                                .Where(t => (t.PnlUsd ?? 0m) <= 0m)
                                .Select(t => t.ClosedAt ?? t.OpenedAt)
                                .DefaultIfEmpty(DateTime.MinValue)
                                .Max();

                            var elapsedLoss = DateTime.UtcNow - sinceLoss;

                            if (sinceLoss > DateTime.MinValue
                                && elapsedLoss.TotalMinutes < opts.SameSideLossBlockMinutes)
                            {
                                log.LogInformation(
                                    "[TradingBot] {Strat} signalled {Side} but the last {Side} trade " +
                                    "lost {Mins:F0} min ago, inside the {Block} min same-side block. " +
                                    "Not digging.",
                                    strat, decision.Side, decision.Side, elapsedLoss.TotalMinutes,
                                    opts.SameSideLossBlockMinutes);

                                await SafeRecordAsync(
                                    configRepo.RecordEntryRefusalAsync(
                                        $"{strat} {decision.Side} blocked: last {decision.Side} trade " +
                                        $"lost {elapsedLoss.TotalMinutes:F0} min ago (block " +
                                        $"{opts.SameSideLossBlockMinutes} min)", ct),
                                    "same-side loss block refusal");

                                continue;
                            }
                        }

                        // At most MaxOpenHighVolume news-print positions at once: qualifying
                        // buckets cluster, and both sides of one event can qualify. Only rows
                        // that positively carry a waiver path count; a null entry_path is
                        // unknown, not this path.
                        if (opts.MaxOpenHighVolume > 0
                            && EntryPaths.IsWaiver(decision.Flow?.EntryPath))
                        {
                            var openHighVolume = stratTrades.Count(t =>
                                EntryPaths.IsWaiver(t.EntryPath));

                            if (openHighVolume >= opts.MaxOpenHighVolume)
                            {
                                log.LogInformation(
                                    "[TradingBot] {Strat} signalled {Side} through the high-volume " +
                                    "waiver but {Count} such position(s) are already open, at the " +
                                    "{Max} limit. Holding. The ratio path is unaffected.",
                                    strat, decision.Side, openHighVolume, opts.MaxOpenHighVolume);

                                await SafeRecordAsync(
                                    configRepo.RecordEntryRefusalAsync(
                                        $"{strat} {decision.Side} blocked: {openHighVolume} " +
                                        $"high-volume position(s) already open " +
                                        $"(max {opts.MaxOpenHighVolume})", ct),
                                    "high-volume concurrency refusal");

                                continue;
                            }
                        }

                        // News-print entries: on this path the side is the sign of the flow,
                        // so an entry on the opposite side to the previous one is the flow
                        // turning over (recorded as HighVolumeReversal). After a target exit,
                        // the same side is locked until the flow turns; HighVolumeTpLockMinutes
                        // only stops that lock lasting forever (0 = never expires).
                        var isWaiverReversal = false;

                        if (EntryPaths.IsWaiver(decision.Flow?.EntryPath))
                        {
                            var lastHv = accountTrades
                                .Where(t => EntryPaths.IsWaiver(t.EntryPath))
                                .OrderByDescending(t => t.OpenedAt)
                                .FirstOrDefault();

                            // Every opposite-side entry counts as a reversal, not only post-TP ones.
                            isWaiverReversal = lastHv is not null
                                && !string.Equals(lastHv.Side, decision.Side, StringComparison.OrdinalIgnoreCase);

                            var tookTarget = lastHv?.CloseReason is "TP" or "EXCHANGE_TP";

                            var lockAgeMinutes = lastHv?.ClosedAt is { } closedAt
                                ? (DateTime.UtcNow - closedAt).TotalMinutes
                                : 0.0;

                            var lockLive = opts.HighVolumeTpLockMinutes <= 0
                                        || lockAgeMinutes < opts.HighVolumeTpLockMinutes;

                            if (tookTarget && lockLive
                                && string.Equals(lastHv!.Side, decision.Side, StringComparison.OrdinalIgnoreCase))
                            {
                                log.LogInformation(
                                    "[TradingBot] {Strat} signalled {Side} through the high-volume " +
                                    "waiver, but trade {LastId} took its target on {Side} {Mins:F0} " +
                                    "min ago and the flow has not turned over since. Volume above " +
                                    "the threshold is not enough — the same side needs the OTHER " +
                                    "side's flow first.",
                                    strat, decision.Side, lastHv.Id, decision.Side, lockAgeMinutes);

                                await SafeRecordAsync(
                                    configRepo.RecordEntryRefusalAsync(
                                        $"{strat} {decision.Side} blocked: trade {lastHv.Id} took " +
                                        $"target on {decision.Side} {lockAgeMinutes:F0} min ago; " +
                                        "waiver re-entry needs the flow to reverse", ct),
                                    "high-volume target-lock refusal");

                                continue;
                            }
                        }

                        log.LogInformation("[TradingBot] Opening {Strat} ({Side}) position {Num}/{Max} for {Symbol}{Rationale}",
                            strat, decision.Side, stratTrades.Count + 1, opts.MaxOpenTradesPerStrategy, opts.Symbol,
                            decision.Rationale != null ? $" [{decision.Rationale}]" : "");

                        try
                        {
                            // Geometry goes into the engine because the exchange-side OCO is
                            // armed inside it. The entry path is written on the INSERT so the
                            // row never exists without it.
                            var trade = await orderEngine.OpenPositionAsync(
                                opts.Symbol, strat, decision.Side, currentPrice.Value, opts.CapitalUsd, opts.PositionPctOfCapital, ct,
                                decision.Geometry,
                                isWaiverReversal
                                    ? EntryPaths.HighVolumeReversal
                                    : decision.Flow?.EntryPath);

                            state.AddOpenTrade(trade);
                            state.SetLastEntryAt(strat, DateTime.UtcNow);

                            if (signalId is { } takenId)
                                await SafeRecordAsync(
                                    signals.AttachTradeAsync(takenId, trade.Id, ct),
                                    "signal to trade link");

                            // What sizing produced after the venue's lot grid.
                            await SafeRecordAsync(
                                configRepo.RecordSizingNoteAsync(
                                    $"{trade.Quantity} {opts.Symbol} @ ${trade.EntryPrice} " +
                                    $"= ${trade.NotionalUsd:F2} ({strat} {decision.Side})", ct),
                                "sizing note");

                            await SafeRecordAsync(
                                repo.RecordEntryEvidenceAsync(
                                    trade.Id, decision.Composite,
                                    decision.Rationale, ct),
                                "entry evidence");

                            // The exit levels are what exit evaluation reads, so a failed
                            // write is escalated rather than swallowed. The position is open
                            // either way and must stay managed.
                            if (decision.Geometry is { } signalGeometry)
                            {
                                // Re-anchored onto the actual fill price: the distances are
                                // the decision, the prices follow the real fill.
                                var geometry = signalGeometry.RebaseTo(trade.EntryPrice, decision.Side);

                                try
                                {
                                    await repo.RecordEntryGeometryAsync(
                                        trade.Id, geometry.StopPrice, geometry.TargetPrice,
                                        (decimal)geometry.AtrPctUsed, ct);

                                    trade.StopPrice   = geometry.StopPrice;
                                    trade.TargetPrice = geometry.TargetPrice;
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    log.LogCritical(ex,
                                        "[TradingBot] Trade {Id} is OPEN but its stop ({Stop}) and target " +
                                        "({Target}) could not be persisted. The bot will manage it with " +
                                        "the configured {Sl:P2}/{Tp:P2} instead, which is not what this " +
                                        "entry was sized against. Set the levels by hand or close it.",
                                        trade.Id, geometry.StopPrice, geometry.TargetPrice,
                                        opts.StopLossPct, opts.TakeProfitPct);
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // A refused entry is normal live. Caught per strategy so the others
                            // still run; no cooldown stamp since nothing opened. An unfilled
                            // maker entry is expected, so it is a warning, not an error.
                            if (ex is MakerEntryNotFilledException)
                                log.LogWarning(
                                    "[TradingBot] Entry for {Strat} ({Side}) did not fill: {Message}",
                                    strat, decision.Side, ex.Message);
                            else
                                log.LogError(ex,
                                    "[TradingBot] Entry for {Strat} ({Side}) was not placed: {Message}",
                                    strat, decision.Side, ex.Message);

                            await SafeRecordAsync(
                                configRepo.RecordEntryRefusalAsync(
                                    $"{strat} {decision.Side}: {ex.Message}", ct),
                                "entry refusal");
                        }
                    }
                }
            }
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
