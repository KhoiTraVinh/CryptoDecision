namespace CryptoDecision.Shared.Bot;

/// <summary>
/// The one trading account this process serves (one container per account). <c>Id</c> matches
/// bot_config.id and client_link.id.
/// </summary>
public sealed record BotAccount(int Id)
{
    public const int OperatorId = 1;

    /// <summary>The operator's own account; the default.</summary>
    public static readonly BotAccount Operator = new(OperatorId);

    public bool IsOperator => Id == OperatorId;

    public override string ToString() =>
        IsOperator ? "account 1 (operator)" : $"account {Id}";
}
