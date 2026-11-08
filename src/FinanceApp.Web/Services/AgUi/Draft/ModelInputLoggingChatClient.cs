using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Draft;

/// <summary>
/// Diagnostic: logs what is sent to the model (roles, content kinds, tool names) and what comes back (content kinds,
/// tool-call names, round count), because several AG-UI problems found in the spike were only visible there
/// (duplicated history, a tool schema that arrived empty). Small models also sometimes write a tool call out as plain
/// text (for example Qwen's <c>&lt;tool_call&gt;</c> markup) instead of a structured call; that is flagged here.
/// Never logs message text or tool arguments. Only wired in when <c>AgUi:LogModelInput</c> is true.
/// </summary>
public sealed class ModelInputLoggingChatClient(IChatClient inner, ILogger logger) : DelegatingChatClient(inner)
{
    // Text that looks like a tool call written as prose instead of a real (structured) tool call.
    private static readonly string[] FakeToolCallMarkers = ["<tool_call>", "<function=", "<|tool_call"];

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        logger.LogInformation("[LLM-IN] tools=[{Tools}] messages={Count}",
            string.Join(",", options?.Tools?.Select(t => t.Name) ?? []), list.Count);
        foreach (var message in list)
        {
            logger.LogInformation("[LLM-IN]   {Role}: {Kinds}", message.Role,
                string.Join(" | ", message.Contents.Select(c => c switch
                {
                    TextContent => "text",
                    FunctionCallContent f => "call " + f.Name,
                    FunctionResultContent => "result",
                    _ => c.GetType().Name,
                })));
        }

        var calls = new List<string>();
        var textChars = 0;
        var fakeToolCall = false;
        var head = "";

        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
        {
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent f:
                        calls.Add(f.Name);
                        break;
                    case TextContent t when !string.IsNullOrEmpty(t.Text):
                        textChars += t.Text.Length;
                        if (head.Length < 64)
                        {
                            head += t.Text;
                        }
                        break;
                }
            }

            yield return update;
        }

        // Only the marker is checked (never logged as content), so no message text reaches the log.
        fakeToolCall = FakeToolCallMarkers.Any(m => head.Contains(m, StringComparison.Ordinal));

        logger.LogInformation("[LLM-OUT] calls=[{Calls}] textChars={TextChars}", string.Join(",", calls), textChars);
        if (fakeToolCall && calls.Count == 0)
        {
            logger.LogWarning("[LLM-OUT] the model wrote a tool call as plain text instead of a structured call; nothing will run.");
        }
    }
}
