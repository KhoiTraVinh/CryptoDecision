namespace CryptoDecision.BotService.Exchanges;

/// <summary>The three values every signed OKX request needs.</summary>
public sealed record OkxCredentials(string ApiKey, string Secret, string Passphrase);

/// <summary>Credentials <see cref="OkxSignedClient"/> signs with: configured or app-linked.</summary>
public interface IOkxCredentialSource
{
    /// <summary>Credentials to sign with, or null when there are none to use.</summary>
    Task<OkxCredentials?> GetAsync(CancellationToken ct);

    /// <summary>
    /// Null when a signed call could be made, else the reason. Answers from a snapshot, so it
    /// can gate non-async parts of the order path.
    /// </summary>
    string? DescribeRefusal();

    /// <summary>One line for the startup banner: which account this process trades.</summary>
    string Describe();

    /// <summary>Loads the snapshot <see cref="DescribeRefusal"/> answers from.</summary>
    Task PrimeAsync(CancellationToken ct);
}

/// <summary>Credentials from Okx:ApiKey / ApiSecret / Passphrase; used when the client API is off.</summary>
public sealed class ConfiguredOkxCredentialSource(OkxOptions opts) : IOkxCredentialSource
{
    public Task<OkxCredentials?> GetAsync(CancellationToken ct) =>
        Task.FromResult(opts.HasCredentials
            ? new OkxCredentials(opts.ApiKey, opts.ApiSecret, opts.Passphrase)
            : null);

    public string? DescribeRefusal() =>
        opts.HasCredentials
            ? null
            : "OKX API credentials are not configured (Okx:ApiKey, Okx:ApiSecret, Okx:Passphrase).";

    public string Describe() =>
        opts.HasCredentials
            ? "configured credentials (Okx:ApiKey), i.e. the operator's own account"
            : "no credentials";

    public Task PrimeAsync(CancellationToken ct) => Task.CompletedTask;
}
