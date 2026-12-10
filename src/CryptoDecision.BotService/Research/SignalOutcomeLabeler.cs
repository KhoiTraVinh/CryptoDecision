using CryptoDecision.Shared.Bot;
using CryptoDecision.Shared.Signals;
using Npgsql;

namespace CryptoDecision.BotService.Research;

/// <summary>
/// Labels every recorded signal, traded or not, with what the market did next. Runs outside
/// the trading loop and only touches unresolved rows, so reruns resume safely.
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
            if (!coverage.Sufficient)
                log.LogInformation(
                    "[Labeler] {Decided} decided signal(s) spanning {Days:F1} day(s) — below the " +
                    "{Minimum}-signal / 7-day floor. Nothing in signal_outcomes is evidence " +
                    "yet; it describes one market regime. Do not tune thresholds from it.",
                    coverage.Decided,
                    coverage is { First: { } f, Last: { } l } ? (l - f).TotalDays : 0.0,
                    OutcomeCoverage.MinimumForStatistics);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex,
                "[Labeler] Pass failed. The unresolved rows stay unresolved and the next " +
                "pass retries them.");
        }
    }

    /// <summary>Hold horizon from bot_config, so labels match the bot's real hold limit.</summary>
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

    /// <summary>Off stops the tick-table scan without stopping the bot.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>One symbol, not a collection: the binder appends to collections instead of replacing.</summary>
    public string Symbol { get; set; } = "SOLUSDT";

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Used only when bot_config cannot be read.</summary>
    public int HorizonMinutes { get; set; } = 720;

    /// <summary>Raise to re-label every row under corrected rules.</summary>
    public int LabelVersion { get; set; } = 1;
}
