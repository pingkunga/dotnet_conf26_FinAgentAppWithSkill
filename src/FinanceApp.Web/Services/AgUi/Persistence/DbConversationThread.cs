using System.Text;
using System.Text.Json;
using FinanceApp.Core.Entities;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Persistence;

/// <summary>
/// A saved chat for the persistence chat page: the <see cref="IConversationThread"/> a <c>UIAgent</c> writes to while it runs and
/// reads from when <c>AgentContext.RestoreAsync</c> puts the chat back on screen. One row per streamed update in
/// <c>ConversationUpdates</c>, owned by the signed-in user (every read and write goes through <see cref="UserDbContextFactory"/>:
/// a short-lived context per operation, user from the circuit only).
/// </summary>
/// <remarks>
/// <c>UIAgent</c> calls <see cref="CompleteTurn"/> after EVERY round, also when it stops to wait for an approval, so a turn is only
/// moved into the pending exchange there. Nothing reaches the database until <see cref="CompleteExchange"/> runs, which the page
/// calls when the conversation is Idle; <see cref="Abandon"/> drops the half-finished exchange after an error.
/// </remarks>
public sealed class DbConversationThread : IConversationThread
{
    // Stored as text, not jsonb: jsonb reorders keys and the "$type" discriminator is no longer first, which is why out-of-order
    // metadata must be allowed when reading.
    private static readonly JsonSerializerOptions Json = new(AIJsonUtilities.DefaultOptions) { AllowOutOfOrderMetadataProperties = true };

    private readonly UserDbContextFactory _factory;
    private readonly List<ChatResponseUpdate> _committed;
    private readonly List<ChatResponseUpdate> _turn = [];
    private readonly List<ChatResponseUpdate> _pending = [];

    private DbConversationThread(UserDbContextFactory factory, string threadId, List<ChatResponseUpdate> committed)
    {
        _factory = factory;
        ThreadId = threadId;
        _committed = committed;
    }

    public string ThreadId { get; }

    public bool IsStateful => false;

    public string? ConversationId => null;

    /// <summary>True while a saved chat is being put back on screen: the page must not treat it as live.</summary>
    public bool Restoring { get; set; }

    /// <summary>True when something was saved for this thread.</summary>
    public bool HasHistory => _committed.Count > 0;

    /// <summary>Loads the saved updates of <paramref name="threadId"/> for the signed-in user (none for another user's thread).</summary>
    public static async Task<DbConversationThread> LoadAsync(UserDbContextFactory factory, string threadId, CancellationToken cancellationToken = default)
    {
        await using var db = factory.Create();
        var rows = await db.ConversationUpdates
            .Where(u => u.ThreadId == threadId)
            .OrderBy(u => u.Seq)
            .Select(u => u.Json)
            .ToListAsync(cancellationToken);
        var committed = rows
            .Select(json => JsonSerializer.Deserialize<ChatResponseUpdate>(json, Json)
                ?? throw new InvalidOperationException("The saved conversation contains an invalid update."))
            .ToList();
        return new DbConversationThread(factory, threadId, committed);
    }

    /// <summary>A new, empty chat (nothing is written until its first exchange is complete).</summary>
    public static DbConversationThread CreateEmpty(UserDbContextFactory factory, string threadId)
        => new(factory, threadId, []);

    public void AppendUserMessage(ChatMessage message)
        => _turn.Add(Strip(new ChatResponseUpdate(message.Role, [.. message.Contents])));

    public void AppendUpdate(ChatResponseUpdate update) => _turn.Add(Strip(update));

    public void CompleteTurn()
    {
        _pending.AddRange(_turn);
        _turn.Clear();
    }

    /// <summary>Writes the whole finished exchange in one transaction. Call when the conversation is Idle.</summary>
    public void CompleteExchange()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        using var db = _factory.Create();
        var userId = _factory.UserId;
        var next = (db.ConversationUpdates.Where(u => u.ThreadId == ThreadId).Max(u => (long?)u.Seq) ?? -1) + 1;
        foreach (var update in _pending)
        {
            db.ConversationUpdates.Add(new ConversationUpdate
            {
                UserId = userId,
                ThreadId = ThreadId,
                Seq = next++,
                Json = JsonSerializer.Serialize(update, Json),
            });
        }

        if (db.ChatConversations.FirstOrDefault(c => c.ThreadId == ThreadId) is { } current)
        {
            current.UpdatedAtUtc = DateTime.UtcNow;
        }

        db.SaveChanges();   // one SaveChanges is one transaction: the exchange is saved whole or not at all
        _committed.AddRange(_pending);
        _pending.Clear();
    }

    /// <summary>Drops the half-finished exchange (after an error). Nothing of it was written.</summary>
    public void Abandon()
    {
        _turn.Clear();
        _pending.Clear();
    }

    public IReadOnlyList<ChatResponseUpdate> GetUpdates()
    {
        var texts = new Dictionary<string, StringBuilder>();
        var restored = new List<ChatResponseUpdate>(_committed.Count + _pending.Count);
        foreach (var stored in _committed.Concat(_pending))
        {
            var update = Copy(stored);
            foreach (var result in update.Contents.OfType<FunctionResultContent>())
            {
                // A string result comes back from JSON as a JsonElement; the components want the string.
                if (result.Result is JsonElement { ValueKind: JsonValueKind.String } text)
                {
                    result.Result = text.GetString();
                }
            }

            // The rich-text snapshots are not stored, they are rebuilt from the text.
            MarkdownRichTextChatClient.AddSnapshot(update, texts);
            restored.Add(update);
        }

        return restored;
    }

    /// <summary>What the user answered for an approval request (from the saved or pending updates), or null if there is no answer.</summary>
    public (bool Approved, string? Reason)? DecisionFor(string requestId)
    {
        foreach (var update in _committed.Concat(_pending))
        {
            foreach (var response in update.Contents.OfType<ToolApprovalResponseContent>())
            {
                if (response.RequestId == requestId)
                {
                    return (response.Approved, response.Reason);
                }
            }
        }

        return null;
    }

    // The rich-text snapshot is added by MarkdownRichTextChatClient while streaming; it is derived data, so it is not stored.
    private static ChatResponseUpdate Strip(ChatResponseUpdate update) => new()
    {
        Role = update.Role,
        AuthorName = update.AuthorName,
        MessageId = update.MessageId,
        ResponseId = update.ResponseId,
        CreatedAt = update.CreatedAt,
        FinishReason = update.FinishReason,
        Contents = update.Contents.Where(c => c is not RichTextContent).ToList(),
    };

    private static ChatResponseUpdate Copy(ChatResponseUpdate update) => new()
    {
        Role = update.Role,
        AuthorName = update.AuthorName,
        MessageId = update.MessageId,
        ResponseId = update.ResponseId,
        CreatedAt = update.CreatedAt,
        FinishReason = update.FinishReason,
        Contents = [.. update.Contents],
    };
}
