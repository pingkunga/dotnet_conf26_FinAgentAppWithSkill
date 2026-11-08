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

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = Trim(messages);
        Note(sent);
        return base.GetStreamingResponseAsync(sent, options, cancellationToken);
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = Trim(messages);
        Note(sent);
        return base.GetResponseAsync(sent, options, cancellationToken);
    }
}
