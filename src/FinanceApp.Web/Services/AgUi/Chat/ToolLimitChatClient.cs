using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Chat;

/// <summary>
/// Takes the tools away from the model for one call, so all it can do is answer in text, in two cases a small model
/// does not get out of on its own:
/// <list type="bullet">
/// <item>The message it is about to answer is a REJECTED tool call. Left alone it asks for the same call again, forever
/// (a real run looped for hundreds of rounds, instructions or not).</item>
/// <item>It already used <paramref name="maxToolResultsPerTurn"/> tool results since the user's last message. With an
/// approval card per call this is the "approve, approve, approve..." loop (a real run tried month counts 168, 167, ...
/// by hand). The function-invocation limit built into the framework does not cover it, because every approval round
/// is a separate request.</item>
/// </list>
/// The next user message brings the tools back and the count starts again.
/// </summary>
public sealed class ToolLimitChatClient(IChatClient inner, int maxToolResultsPerTurn = ToolLimitChatClient.DefaultMaxToolResultsPerTurn)
    : DelegatingChatClient(inner)
{
    /// <summary>Enough for load_skill, a reference read and a few script runs in one question.</summary>
    public const int DefaultMaxToolResultsPerTurn = 8;

    /// <summary>True when the last message is a tool result that reports a rejected call.</summary>
    public static bool EndsWithRejection(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return false;
        }

        var results = messages[^1].Contents.OfType<FunctionResultContent>().ToList();
        return results.Count > 0
            && results.All(r => r.Result?.ToString()?.Contains("rejected", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>Tool results since the user's last own message (a resume after Approve/Reject is not one).</summary>
    public static int ToolResultsThisTurn(IReadOnlyList<ChatMessage> messages)
    {
        var lastUserText = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User && messages[i].Contents.OfType<TextContent>().Any())
            {
                lastUserText = i;
                break;
            }
        }

        var count = 0;
        for (var i = lastUserText + 1; i < messages.Count; i++)
        {
            count += messages[i].Contents.OfType<FunctionResultContent>().Count();
        }

        return count;
    }

    private (IReadOnlyList<ChatMessage> Messages, ChatOptions? Options) Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        if (options is null || (!EndsWithRejection(list) && ToolResultsThisTurn(list) < maxToolResultsPerTurn))
        {
            return (list, options);
        }

        var copy = options.Clone();
        copy.Tools = null;
        copy.ToolMode = null;
        copy.AllowMultipleToolCalls = null;
        return (list, copy);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (list, opts) = Prepare(messages, options);
        return base.GetStreamingResponseAsync(list, opts, cancellationToken);
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (list, opts) = Prepare(messages, options);
        return base.GetResponseAsync(list, opts, cancellationToken);
    }
}
