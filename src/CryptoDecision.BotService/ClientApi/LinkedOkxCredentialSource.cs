using CryptoDecision.BotService.Exchanges;
using CryptoDecision.Shared.Bot;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>
/// Signs with the key linked through the app for this process's account, read from
/// <c>client_link</c>.
///
/// Deliberately never falls back to Okx__ApiKey: a silent fallback would trade the
/// operator's own account the moment a customer unlinks. No link means no trading.
/// </summary>
public sealed class LinkedOkxCredentialSource(
    ClientLinkStore store,
    BotAccount account,
    ILogger<LinkedOkxCredentialSource> log) : IOkxCredentialSource
{
    // Cached briefly to keep the order path off the database. The TTL is also how long an
    // unlink made in another process can take to apply here.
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

    public string? DescribeRefusal()
    {
        // Only seen if asked before PrimeAsync completes; costs one skipped cycle.
        if (!_primed)
            return "the linked OKX key has not been loaded yet.";

        return _cached is null
            ? "no OKX key is linked through the app yet (client_link is empty)."
            : null;
    }

    public string Describe() =>
        _cached is null
            ? "the app-linked key — none linked, so no orders can be placed"
            : $"the app-linked key {ClientLinkStore.Mask(_cached.ApiKey)}";

    /// <summary>
    /// Forces the next read to hit the database, so a re-link or unlink in this process takes
    /// effect immediately.
    /// </summary>
    public void Invalidate() => _loadedAt = DateTime.MinValue;

    public async Task PrimeAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await LoadAsync(ct); }
        finally { _gate.Release(); }
    }
}
