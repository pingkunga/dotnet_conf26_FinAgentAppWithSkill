namespace FinanceApp.Core.Entities;

/// <summary>
/// The saved chat a user is in right now on the persistence chat page: one row per user. "New chat" replaces the
/// <see cref="ThreadId"/>; the earlier thread's <see cref="ConversationUpdate"/> rows stay in the database.
/// </summary>
public sealed class ChatConversation
{
    public Guid UserId { get; set; }

    public required string ThreadId { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
