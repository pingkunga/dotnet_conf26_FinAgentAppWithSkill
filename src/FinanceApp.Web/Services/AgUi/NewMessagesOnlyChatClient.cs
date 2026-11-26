using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// For agents that keep the conversation in a server-side session store (Step S6): sends only the messages that
/// come AFTER the last assistant message, instead of the whole history. The server already holds the earlier turns,
/// and resending them makes the model see every turn several times over, with the growth roughly quadratic
/// (spike S5: 5 turns became 21 user messages). A resume after an approval is just the response message, which the
/// server pairs with the request it stored.
/// </summary>
/// <remarks>
/// Only for endpoints backed by a store (<c>/agui/chat</c>). <c>/agui/draft</c> has no store and needs the full history.
/// The UI still keeps the full history locally for display. If the server restarts, its in-memory store is gone and the
/// model continues without the earlier turns; the page's New chat button starts a clean thread.
/// </remarks>
public sealed class NewMessagesOnlyChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private int _userTurn;

    /// <summary>
    /// Counts the user's own messages sent so far (a resume after Approve/Reject is not one). The UI uses it to tell
    /// "the model retried inside the same turn" from "the user asked again", see <see cref="RejectedCallGuard"/>.
    /// </summary>
    public int UserTurn => Volatile.Read(ref _userTurn);

    private void Note(IReadOnlyList<ChatMessage> sent)
    {
        if (sent.Count > 0 && sent[^1].Role == ChatRole.User && sent[^1].Contents.OfType<TextContent>().Any())
        {
            Interlocked.Increment(ref _userTurn);
        }
    }

    public static IReadOnlyList<ChatMessage> Trim(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var lastAssistant = list.FindLastIndex(m => m.Role == ChatRole.Assistant);
        return lastAssistant < 0 ? list : list.Skip(lastAssistant + 1).ToList();
    }

    /// <summary>How many earlier messages a resent conversation carries at most (the UI still shows all of them).</summary>
    public const int MaxTranscriptMessages = 24;

    private int _resendTranscript;

    /// <summary>
    /// For a conversation put back from storage: its memory on the server (an in-memory session store) may be gone after hours or
    /// a restart, so the NEXT request carries the earlier conversation once, as plain text, then trimming goes on as before.
    /// Only the page that restores a saved chat calls this; other pages are unaffected.
    /// </summary>
    public void ResendTranscriptOnce() => Volatile.Write(ref _resendTranscript, 1);

    /// <summary>
    /// The earlier user and assistant text (at most <see cref="MaxTranscriptMessages"/> messages, the latest ones), then the new
    /// messages (everything after the last assistant message). Tool calls, results and approvals of the earlier turns are left out:
    /// they would be orphans for the model, and the answers already carry what it learned from them.
    /// </summary>
    public static IReadOnlyList<ChatMessage> BuildTranscript(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var lastAssistant = list.FindLastIndex(m => m.Role == ChatRole.Assistant);
        var earlier = (lastAssistant < 0 ? [] : list.Take(lastAssistant + 1))
            .Where(m => m.Role == ChatRole.User || m.Role == ChatRole.Assistant)
            .Select(m => new ChatMessage(m.Role, [.. m.Contents.OfType<TextContent>().Where(t => !string.IsNullOrEmpty(t.Text))]))
            .Where(m => m.Contents.Count > 0)
            .TakeLast(MaxTranscriptMessages)
            .ToList();
        earlier.AddRange(lastAssistant < 0 ? list : list.Skip(lastAssistant + 1));
        return earlier;
    }

    private IReadOnlyList<ChatMessage> Select(IEnumerable<ChatMessage> messages)
        => Interlocked.Exchange(ref _resendTranscript, 0) == 1 ? BuildTranscript(messages) : Trim(messages);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = Select(messages);
        Note(sent);
        return base.GetStreamingResponseAsync(sent, options, cancellationToken);
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = Select(messages);
        Note(sent);
        return base.GetResponseAsync(sent, options, cancellationToken);
    }
}
