using FinanceApp.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace FinanceApp.Web.Services.AgUi.Persistence;

/// <summary>
/// Which saved chat the signed-in user is in on the persistence chat page: one current thread per user. The user comes from the
/// circuit (<see cref="UserDbContextFactory"/>), never from an argument. "New chat" switches to a new thread id; the earlier
/// thread's rows stay in the database.
/// </summary>
public sealed class ConversationStore(UserDbContextFactory factory)
{
    /// <summary>The user's current thread id; creates one the first time.</summary>
    public async Task<string> GetOrCreateCurrentThreadIdAsync(CancellationToken cancellationToken = default)
    {
        await using (var db = factory.Create())
        {
            if (await db.ChatConversations.FirstOrDefaultAsync(cancellationToken) is { } existing)
            {
                return existing.ThreadId;
            }
        }

        try
        {
            return await StartNewAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another circuit of the same user created it a moment ago (one row per user): use theirs.
            await using var db = factory.Create();
            return (await db.ChatConversations.FirstAsync(cancellationToken)).ThreadId;
        }
    }

    /// <summary>Makes a new thread the user's current chat and returns its id.</summary>
    public async Task<string> StartNewAsync(CancellationToken cancellationToken = default)
    {
        var threadId = Guid.NewGuid().ToString("N");
        await using var db = factory.Create();
        if (await db.ChatConversations.FirstOrDefaultAsync(cancellationToken) is { } current)
        {
            current.ThreadId = threadId;
            current.UpdatedAtUtc = DateTime.UtcNow;
        }
        else
        {
            db.ChatConversations.Add(new ChatConversation { UserId = factory.UserId, ThreadId = threadId, UpdatedAtUtc = DateTime.UtcNow });
        }

        await db.SaveChangesAsync(cancellationToken);
        return threadId;
    }
}
