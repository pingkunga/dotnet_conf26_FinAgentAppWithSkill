using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Draft;

/// <summary>
/// Diagnostic: logs what is actually sent to the model (roles, content kinds, tool names), because several AG-UI
/// problems found in the spike were only visible there (duplicated history, a tool schema that arrived empty).
/// Never logs message text or tool arguments. Only wired in when <c>AgUi:LogModelInput</c> is true.
/// </summary>
public sealed class ModelInputLoggingChatClient(IChatClient inner, ILogger logger) : DelegatingChatClient(inner)
{
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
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

        return base.GetStreamingResponseAsync(list, options, cancellationToken);
    }
}
