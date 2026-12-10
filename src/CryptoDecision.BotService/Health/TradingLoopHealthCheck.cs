using CryptoDecision.BotService.Bot;
using CryptoDecision.Shared.Bot;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CryptoDecision.BotService.Health;

/// <summary>
/// Unhealthy when the trading loop stops turning. Reads in-process
/// <see cref="BotStateService.LastEvalAt"/>, not the DB heartbeat, so it tests only the loop.
/// </summary>
public sealed class TradingLoopHealthCheck(BotStateService state) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        // A bot the operator stopped is not a stalled bot.
        if (!state.IsRunning)
            return Task.FromResult(HealthCheckResult.Healthy("Bot is stopped."));

        var window  = BotLiveness.StaleAfter(state.Options.EvalIntervalSeconds);
        var lastEval = state.LastEvalAt;

        // Measured from start, so a loop hung before its first cycle is not excused forever.
        if (lastEval is null)
        {
            var since = state.RunningSince;
            var waiting = since.HasValue ? DateTime.UtcNow - since.Value : TimeSpan.Zero;

            return Task.FromResult(waiting <= window
                ? HealthCheckResult.Healthy(
                    "Started; first evaluation cycle has not begun yet.",
                    Data(waiting, window, lastEval))
                : HealthCheckResult.Unhealthy(
                    $"Running for {waiting.TotalSeconds:F0}s without beginning a single " +
                    $"evaluation cycle (allowed {window.TotalSeconds:F0}s).",
                    data: Data(waiting, window, lastEval)));
        }

        var stale = DateTime.UtcNow - lastEval.Value;

        if (stale <= window)
            return Task.FromResult(HealthCheckResult.Healthy(
                "Trading loop is turning.", Data(stale, window, lastEval)));

        // 503 marks the container unhealthy; docker does not restart it.
        return Task.FromResult(HealthCheckResult.Unhealthy(
            $"Trading loop last began a cycle {stale.TotalSeconds:F0}s ago, over the " +
            $"{window.TotalSeconds:F0}s allowed for an evaluation interval of " +
            $"{state.Options.EvalIntervalSeconds}s. The process is alive but not trading.",
            data: Data(stale, window, lastEval)));
    }

    private static Dictionary<string, object> Data(
        TimeSpan elapsed, TimeSpan window, DateTime? lastEval) => new()
    {
        ["secondsSinceLastCycle"] = Math.Round(elapsed.TotalSeconds),
        ["allowedSeconds"]        = Math.Round(window.TotalSeconds),
        ["lastEvalAt"]            = lastEval?.ToString("O") ?? "never",
    };
}
