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
            if (update.Role != ChatRole.User && update.MessageId is { } id)
            {
                var firstText = -1;
                for (var i = 0; i < update.Contents.Count; i++)
                {
                    if (update.Contents[i] is TextContent)
                    {
                        firstText = i;
                        break;
                    }
                }

                if (firstText >= 0)
                {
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

            yield return update;
        }
    }
}
