namespace FinanceApp.Core.Entities;

/// <summary>
/// One streamed update of a saved chat (a <c>ChatResponseUpdate</c> serialized to JSON). Key: (UserId, ThreadId, Seq);
/// the query filter in <see cref="FinanceDbContext"/> keeps a user from reading another user's rows.
/// </summary>
public sealed class ConversationUpdate
{
    public Guid UserId { get; set; }

    public required string ThreadId { get; set; }

    /// <summary>Position in the chat, starting at 0.</summary>
    public long Seq { get; set; }

    /// <summary>
    /// Stored as <c>text</c>, not <c>jsonb</c>: jsonb reorders object keys, which moves the "$type" discriminator that the
    /// polymorphic content types need to be first.
    /// </summary>
    public required string Json { get; set; }
}
