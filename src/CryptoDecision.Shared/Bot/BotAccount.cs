namespace CryptoDecision.Shared.Bot;

/// <summary>
/// Which trading account THIS process is responsible for. One process per account: circuit
/// breakers, open positions, the daily entry cap and credentials all assume a single
/// account, so each account gets its own container.
///
/// A distinct type rather than an int, so it cannot be passed in place of the trade ids
/// and counts it travels beside.
/// </summary>
/// <param name="Id">
/// Matches <c>bot_config.id</c> and <c>client_link.id</c>. 1 is the operator and the
/// default when nothing is configured.
/// </param>
public sealed record BotAccount(int Id)
{
    public const int OperatorId = 1;

    /// <summary>The operator's own account: the default when nothing is set.</summary>
    public static readonly BotAccount Operator = new(OperatorId);

    public bool IsOperator => Id == OperatorId;

    public override string ToString() =>
        IsOperator ? "account 1 (operator)" : $"account {Id}";
}
