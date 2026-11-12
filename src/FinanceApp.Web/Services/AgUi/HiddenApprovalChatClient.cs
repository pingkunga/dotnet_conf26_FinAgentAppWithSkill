using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Wraps an <see cref="IChatClient"/> to restore hidden approval requests as <see cref="ToolApprovalRequestContent"/>.
/// </summary>
/// <param name="inner"></param>
public sealed class HiddenApprovalChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).WithCancellation(cancellationToken))
        {
            yield return Restore(update);
        }
    }

    /// <summary>Replaces each tool call that the server actually meant as an approval request, in place. Anything else is untouched.</summary>
    public static ChatResponseUpdate Restore(ChatResponseUpdate update)
    {
        if (update.RawRepresentation is null
            || update.Contents.OfType<ToolApprovalRequestContent>().Any()
            || !update.Contents.OfType<FunctionCallContent>().Any())
        {
            return update;
        }

        var requestIds = ReadRequestIds(update.RawRepresentation);
        if (requestIds.Count == 0)
        {
            return update;
        }

        for (var i = 0; i < update.Contents.Count; i++)
        {
            if (update.Contents[i] is FunctionCallContent call && requestIds.TryGetValue(call.CallId, out var requestId))
            {
                update.Contents[i] = new ToolApprovalRequestContent(requestId, call);
            }
        }

        return update;
    }

    /// <summary>call id -> request id, from the event's rawEvent. Empty when the event is not a TOOL_CALL_END or has no approval request.</summary>
    private static Dictionary<string, string> ReadRequestIds(object raw)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(raw, raw.GetType()));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.GetString() != "TOOL_CALL_END"
                || !root.TryGetProperty("rawEvent", out var rawEvent) || rawEvent.ValueKind != JsonValueKind.Object
                || !rawEvent.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array)
            {
                return found;
            }

            foreach (var content in contents.EnumerateArray())
            {
                if (content.ValueKind == JsonValueKind.Object
                    && content.TryGetProperty("$type", out var kind) && kind.GetString() == "toolApprovalRequest"
                    && content.TryGetProperty("requestId", out var requestId) && requestId.GetString() is { Length: > 0 } id
                    && content.TryGetProperty("toolCall", out var toolCall) && toolCall.ValueKind == JsonValueKind.Object
                    && toolCall.TryGetProperty("callId", out var callId) && callId.GetString() is { Length: > 0 } call)
                {
                    found[call] = id;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            found.Clear();
        }

        return found;
    }
}
