using System.Net.WebSockets;
using CryptoDecision.IngestionService.Telemetry;

namespace CryptoDecision.IngestionService.WebSocket;

/// <summary>
/// The reconnect → receive → ping lifecycle shared by all exchange WebSocket clients.
/// Subclasses supply the URI, subscription frames, message processing and ping behaviour.
/// </summary>
public abstract class ExchangeWebSocketClient(ILogger logger, FeedLiveness liveness)
{
    /// <summary>
    /// How long a connection may go without a single frame before it is torn down. The
    /// reconnect loop only re-enters on an exception, and a half-open socket never throws:
    /// ReceiveAsync blocks forever while sends still succeed.
    ///
    /// 90 seconds is comfortably past every heartbeat here (OKX 25s, Bybit 20s, Binance 20s).
    /// </summary>
    protected virtual TimeSpan IdleTimeout => TimeSpan.FromSeconds(90);

    /// <summary>
    /// Record that this feed delivered a trade or kline that reached a channel, not merely a
    /// frame. Called by subclasses because only they can tell the two apart.
    /// </summary>
    protected void MarkDataReceived() => liveness.RecordData(ExchangeName);

    /// <summary>Exchange name used in log messages.</summary>
    protected abstract string ExchangeName { get; }

    /// <summary>WebSocket URI to connect to.</summary>
    protected abstract Uri GetConnectionUri();

    /// <summary>Configure the WebSocket before connecting (e.g. KeepAliveInterval).</summary>
    protected virtual void ConfigureWebSocket(ClientWebSocket ws)
    {
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
    }

    /// <summary>Called after connect — send subscription messages here.</summary>
    protected virtual Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>Process a complete (reassembled) message. Override per exchange.</summary>
    protected abstract ValueTask ProcessMessageAsync(MemoryStream ms, ClientWebSocket ws, CancellationToken ct);

    /// <summary>Whether this exchange requires an application-level ping loop.</summary>
    protected virtual bool UsesAppLevelPing => false;

    /// <summary>Interval between app-level pings. Only used if UsesAppLevelPing = true.</summary>
    protected virtual TimeSpan PingInterval => TimeSpan.FromSeconds(20);

    /// <summary>Send a ping frame. Only called if UsesAppLevelPing = true.</summary>
    protected virtual Task SendPingAsync(ClientWebSocket ws, CancellationToken ct)
        => Task.CompletedTask;

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff    = TimeSpan.FromSeconds(1);
        var maxBackoff = TimeSpan.FromSeconds(60);

        // Declared before connecting, so a feed that never connects is still reported.
        liveness.Expect(ExchangeName);

        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            ConfigureWebSocket(ws);

            try
            {
                var uri = GetConnectionUri();
                logger.LogInformation("Connecting to {Exchange} WebSocket: {Uri}", ExchangeName, uri);
                await ws.ConnectAsync(uri, ct);
                logger.LogInformation("{Exchange} WebSocket connected", ExchangeName);

                liveness.RecordConnected(ExchangeName);

                await OnConnectedAsync(ws, ct);
                backoff = TimeSpan.FromSeconds(1); // reset on success

                // Cancelled when the receive loop ends, so the watchdog never outlives its socket.
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                var watchdogTask = WatchdogAsync(ws, connCts.Token);

                try
                {
                    if (UsesAppLevelPing)
                    {
                        var pingTask    = PingLoopAsync(ws, connCts.Token);
                        var receiveTask = ReceiveLoopAsync(ws, ct);

                        await Task.WhenAny(pingTask, receiveTask);

                        await connCts.CancelAsync();

                        try { await pingTask; }    catch (OperationCanceledException) { }
                        try { await receiveTask; } catch (OperationCanceledException) { }
                    }
                    else
                    {
                        await ReceiveLoopAsync(ws, ct);
                    }
                }
                finally
                {
                    await connCts.CancelAsync();
                    try { await watchdogTask; } catch (OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                logger.LogInformation("{Exchange} WebSocket shutting down gracefully", ExchangeName);
                return;
            }
            catch (WebSocketException ex)
            {
                logger.LogWarning(ex, "{Exchange} WebSocket lost. Reconnecting in {Backoff}s",
                    ExchangeName, backoff.TotalSeconds);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Exchange} WebSocket unexpected error. Reconnecting in {Backoff}s",
                    ExchangeName, backoff.TotalSeconds);
            }

            if (!ct.IsCancellationRequested)
            {
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromMilliseconds(
                    Math.Min(backoff.TotalMilliseconds * 2, maxBackoff.TotalMilliseconds));
            }
        }
    }

    /// <summary>Receive loop with fragment reassembly.</summary>
    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;

            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    logger.LogWarning("{Exchange} server closed WebSocket: {Description}",
                        ExchangeName, result.CloseStatusDescription);
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            // Stamped before processing: a message that fails to parse still proves the
            // socket is alive. Usefulness is MarkDataReceived's question.
            liveness.RecordFrame(ExchangeName);

            ms.Position = 0;
            await ProcessMessageAsync(ms, ws, ct);
        }
    }

    /// <summary>
    /// Abort a connection that has stopped delivering frames. <see cref="ClientWebSocket.Abort"/>
    /// rather than a graceful close, which needs the peer to answer; aborting makes the
    /// blocked ReceiveAsync throw so the reconnect loop re-enters.
    /// </summary>
    private async Task WatchdogAsync(ClientWebSocket ws, CancellationToken ct)
    {
        // Checked several times per timeout so detection lags by a fraction of the window.
        var tick = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerSecond, IdleTimeout.Ticks / 6));

        using var timer = new PeriodicTimer(tick);

        while (await timer.WaitForNextTickAsync(ct))
        {
            if (ws.State != WebSocketState.Open) return;

            var idle = liveness.SinceLastFrame(ExchangeName);
            if (idle is not { } silence || silence <= IdleTimeout) continue;

            logger.LogWarning(
                "{Exchange} WebSocket has delivered nothing for {Idle:F0}s, past the {Limit:F0}s " +
                "limit. The socket still reports Open, which is what a half-open connection looks " +
                "like — aborting it so the reconnect loop can run.",
                ExchangeName, silence.TotalSeconds, IdleTimeout.TotalSeconds);

            ws.Abort();
            return;
        }
    }

    private async Task PingLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PingInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (ws.State != WebSocketState.Open) return;
            await SendPingAsync(ws, ct);
            logger.LogDebug("{Exchange} ping sent", ExchangeName);
        }
    }
}
