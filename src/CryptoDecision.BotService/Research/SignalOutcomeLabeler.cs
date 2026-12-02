using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;
using Npgsql;

namespace CryptoDecision.BotService.Research;

/// <summary>
/// Resolves every recorded signal against the tick stream: what the market did after each
/// one, including those never traded.
///
/// A separate hosted service, so it never runs inside the trading loop; every failure is
/// caught and logged, so it cannot affect a trade. Idempotent: one UPDATE touching only
/// unresolved rows, so a rerun or a run after a crash resumes where it stopped.
///
/// Ticks are kept for 7 days and a signal needs its full hold horizon of ticks, so it must
/// be labelled within about six days; a 30-minute cadence leaves wide margin.
/// </summary>
public sealed class SignalOutcomeLabeler(
    NpgsqlDataSource              dataSource,
    SignalOutcomeRepository       repository,
    SignalLabelOptions            options,
    BotAccount                    account,
    ILogger<SignalOutcomeLabeler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            log.LogInformation(
                "[Labeler] Disabled. signal_outcomes will keep collecting signals with no " +
                "outcome attached — statistics built on it will be empty rather than wrong.");
            return;
        }

        log.LogInformation(
            "[Labeler] Starting — symbol {Symbol}, every {Interval}, label version {Version}.",
            options.Symbol, options.Interval, options.LabelVersion);

        using var timer = new PeriodicTimer(options.Interval);

        do
        {
            await RunPassAsync(stoppingToken);
        }
        while (!stoppingToken.IsCancellationRequested
               && await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunPassAsync(CancellationToken ct)
    {
        try
        {
            var horizon  = await ResolveHorizonAsync(ct);
            var labelled = await repository.LabelAsync(
                options.Symbol, horizon, options.LabelVersion, ct);
            var coverage = await repository.GetCoverageAsync(options.Symbol, ct);

            if (labelled > 0)
                log.LogInformation(
                    "[Labeler] Resolved {Count} signal(s) against a {Horizon}-minute horizon. " +
                    "{Decided} decided, {Pending} still open.",
                    labelled, horizon, coverage.Decided, coverage.Pending);

            // Every pass, so the sample size sits next to any number drawn from the table.
            // Information, not Warning: a small sample is a steady state, not an event.
            if (!coverage.Sufficient)
                log.LogInformation(
                    "[Labeler] {Decided} decided signal(s) spanning {Days:F1} day(s) — below the " +
                    "{Minimum}-signal / 7-day floor. Nothing in signal_gate_report is evidence " +
                    "yet; it describes one market regime. Do not tune thresholds from it.",
                    coverage.Decided,
                    coverage is { First: { } f, Last: { } l } ? (l - f).TotalDays : 0.0,
                    OutcomeCoverage.MinimumForStatistics);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never fatal: the next pass finds the same unresolved rows.
            log.LogError(ex,
                "[Labeler] Pass failed. The unresolved rows stay unresolved and the next " +
                "pass retries them.");
        }
    }

    /// <summary>
    /// The hold horizon to score against, read from bot_config so it always matches the limit
    /// the bot would really have held to.
    /// </summary>
    private async Task<int> ResolveHorizonAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using var cmd  = new NpgsqlCommand(
                "SELECT max_hold_minutes FROM bot_config WHERE id = @accountId", conn);
            cmd.Parameters.AddWithValue("accountId", account.Id);

            if (await cmd.ExecuteScalarAsync(ct) is int minutes && minutes > 0) return minutes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(
                "[Labeler] Could not read bot_config.max_hold_minutes ({Err}); scoring this pass " +
                "against the {Fallback}-minute fallback instead.", ex.Message, options.HorizonMinutes);
        }

        return options.HorizonMinutes;
    }
}

public sealed class SignalLabelOptions
{
    public const string Section = "SignalLabeling";

    /// <summary>
    /// Off leaves rows unlabelled. Exists so an operator can stop the tick-table scan on a
    /// loaded host without stopping the bot.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// One symbol, not a collection: the binder appends to collections instead of replacing
    /// them.
    /// </summary>
    public string Symbol { get; set; } = "SOLUSDT";

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Used only when bot_config cannot be read.</summary>
    public int HorizonMinutes { get; set; } = 720;

    /// <summary>
    /// Raise to re-label every row under corrected rules. Rows carry the version that
    /// produced them.
    /// </summary>
    public int LabelVersion { get; set; } = 1;
}
