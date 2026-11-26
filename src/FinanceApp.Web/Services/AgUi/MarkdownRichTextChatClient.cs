using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Adds a structured <see cref="RichTextContent"/> snapshot to each streamed assistant text update, so the Blazor AI
/// components render markdown (headings, lists, tables, code) with their own styles instead of plain text. The model's
/// text is kept as it arrived; the snapshot is re-parsed from the full text of the message on every update.
/// </summary>
public sealed class MarkdownRichTextChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Only the assistant's own text is turned into markdown; text of other roles is left alone.
        var texts = new Dictionary<string, StringBuilder>();

        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            AddSnapshot(update, texts);
            yield return update;
        }
    }

    /// <summary>
    /// Adds the rich-text snapshot to one update: the text of its message so far, parsed. <paramref name="texts"/> holds the
    /// text collected per message id and is shared across the updates of one stream. Also used to rebuild the snapshots of a
    /// saved conversation, which stores the text but not the snapshots.
    /// </summary>
    public static void AddSnapshot(ChatResponseUpdate update, Dictionary<string, StringBuilder> texts)
    {
        if (update.Role == ChatRole.User || update.MessageId is not { } id)
        {
            return;
        }

        var firstText = -1;
        for (var i = 0; i < update.Contents.Count; i++)
        {
            if (update.Contents[i] is TextContent)
            {
                firstText = i;
                break;
            }
        }

        if (firstText < 0)
        {
            return;
        }

        if (!texts.TryGetValue(id, out var text))
        {
            texts[id] = text = new StringBuilder();
        }

        foreach (var content in update.Contents.OfType<TextContent>())
        {
            text.Append(content.Text);
        }

        var snapshot = text.ToString();
        update.Contents.Insert(firstText, new RichTextContent(snapshot, MarkdownRichTextMapper.Parse(snapshot)));
    }
}
