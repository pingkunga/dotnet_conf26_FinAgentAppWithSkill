using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Chat;

/// <summary>
/// Tells the model today's date on EVERY call. The shared chat agent is built once, so the date cannot live in its fixed
/// instructions, and without it the model invents one (a real run saved "today" as 2025-01-27). Uses the same clock as
/// <c>BudgetSkill</c> (server local date) so "no date given" and "today" agree.
/// </summary>
public sealed class CurrentDateChatClient(IChatClient inner, TimeProvider? timeProvider = null) : DelegatingChatClient(inner)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private ChatOptions WithDate(ChatOptions? options)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        var today = _time.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        copy.Instructions = (copy.Instructions is { Length: > 0 } text ? text + "\n" : "")
            + $"Today's date is {today}. When the user does not give a date, pass null for date arguments (the skill then uses today); never guess a date.";
        return copy;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(messages, WithDate(options), cancellationToken);

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, WithDate(options), cancellationToken);
}
