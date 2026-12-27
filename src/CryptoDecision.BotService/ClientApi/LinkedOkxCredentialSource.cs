using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>
/// Signs with this account's app-linked key from <c>client_link</c>. Never falls back to
/// Okx__ApiKey: an unlink must stop trading, not switch to the operator's account.
/// </summary>
public sealed class LinkedOkxCredentialSource(
    ClientLinkStore store,
    BotAccount account,
    ILogger<LinkedOkxCredentialSource> log) : IOkxCredentialSource
{
    // Keeps the order path off the database; also how long an unlink elsewhere takes to apply.
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private OkxCredentials? _cached;
    private DateTime _loadedAt = DateTime.MinValue;
    private volatile bool _primed;

    public async Task<OkxCredentials?> GetAsync(CancellationToken ct)
    {
        if (_primed && DateTime.UtcNow - _loadedAt < Ttl) return _cached;

        await _gate.WaitAsync(ct);
        try
        {
            // Re-checked inside the gate so concurrent callers load only once.
            if (_primed && DateTime.UtcNow - _loadedAt < Ttl) return _cached;
            return await LoadAsync(ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<OkxCredentials?> LoadAsync(CancellationToken ct)
    {
        var was = _cached;

        var creds = await store.GetCredentialsAsync(account.Id, ct);
        _cached   = creds is { } c ? new OkxCredentials(c.ApiKey, c.Secret, c.Passphrase) : null;
        _loadedAt = DateTime.UtcNow;
        _primed   = true;

        // Logged only when the linked key changes.
        if (was is not null && _cached is null)
            log.LogWarning(
                "[ClientApi] No OKX key is linked any more. The bot will place no orders "
              + "until a key is linked through the app.");
        else if (_cached is not null && was?.ApiKey != _cached.ApiKey)
            log.LogWarning(
                "[ClientApi] Now trading the LINKED account ({Masked}). Orders from here "
              + "commit THAT account's funds, not the operator's.",
                ClientLinkStore.Mask(_cached.ApiKey));

        return _cached;
    }

    /// <summary>
    /// Answers from the cache and, once that is stale, reloads it in the background. The trading
    /// loop asks this before it ever signs a request, so without the reload a process that started
    /// with no key linked would refuse forever: only signing refreshed the cache.
    /// </summary>
    public string? DescribeRefusal()
    {
        if (DateTime.UtcNow - _loadedAt >= Ttl) _ = RefreshAsync();

        // Only seen if asked before PrimeAsync completes; costs one skipped cycle.
        if (!_primed)
            return "the linked OKX key has not been loaded yet.";

        return _cached is null
            ? "no OKX key is linked through the app yet (client_link is empty)."
            : null;
    }

    private async Task RefreshAsync()
    {
        try { await GetAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            // The last known answer stands; the next cycle asks again.
            log.LogWarning(ex, "[ClientApi] Could not reload the linked OKX key");
        }
    }

    public string Describe() =>
        _cached is null
            ? "the app-linked key — none linked, so no orders can be placed"
            : $"the app-linked key {ClientLinkStore.Mask(_cached.ApiKey)}";

    /// <summary>Forces the next read to hit the database.</summary>
    public void Invalidate() => _loadedAt = DateTime.MinValue;

    public async Task PrimeAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await LoadAsync(ct); }
        finally { _gate.Release(); }
    }
}
