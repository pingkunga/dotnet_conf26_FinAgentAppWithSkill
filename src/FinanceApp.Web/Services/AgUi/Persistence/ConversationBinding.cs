using Microsoft.AspNetCore.Components.AI;

namespace FinanceApp.Web.Services.AgUi.Persistence;

/// <summary>
/// Connects an <see cref="AgentContext"/> to the <see cref="DbConversationThread"/> that stores it. Needed because the page owns
/// the context (see docs/IssueNote_ChatPageCannotRestore.md): a saved chat is put back BEFORE the first draw, because
/// <c>MessageList</c> only picks up the turns that exist when it first receives the context.
/// </summary>
public static class ConversationBinding
{
    /// <summary>
    /// Puts the saved chat into <paramref name="context"/> (turns, tool chips, answered approvals). Display only: replaying an
    /// answer does not call the model.
    /// </summary>
    public static async Task RestoreAsync(AgentContext context, DbConversationThread conversation)
    {
        if (!conversation.HasHistory)
        {
            return;
        }

        conversation.Restoring = true;
        try
        {
            await context.RestoreAsync();
            ReplayDecisions(context, conversation);
        }
        finally
        {
            conversation.Restoring = false;
        }
    }

    /// <summary>
    /// Saves each finished exchange (when the conversation is Idle, not while an approval waits) and drops it on an error.
    /// A failed save is reported to <paramref name="onSaveFailed"/> instead of breaking the circuit. Dispose to stop.
    /// </summary>
    public static IDisposable Bind(AgentContext context, DbConversationThread conversation, Action<Exception>? onSaveFailed = null)
        => context.RegisterOnStatusChanged(status =>
        {
            try
            {
                if (status == ConversationStatus.Idle)
                {
                    conversation.CompleteExchange();
                }
                else if (status == ConversationStatus.Error)
                {
                    conversation.Abandon();
                }
            }
            catch (Exception ex)
            {
                onSaveFailed?.Invoke(ex);
            }
        });

    /// <summary>
    /// A restored approval card is a request without an answer: show the answer the user gave so the card does not come back with
    /// live Approve/Reject buttons. An approval with no stored answer stays pending.
    /// </summary>
    public static void ReplayDecisions(AgentContext context, DbConversationThread conversation)
    {
        foreach (var approval in context.Turns.SelectMany(t => t.ResponseBlocks).OfType<FunctionApprovalBlock>())
        {
            if (approval.Status != ApprovalStatus.Pending || approval.ApprovalRequest?.RequestId is not { } requestId)
            {
                continue;
            }

            if (conversation.DecisionFor(requestId) is not { } decision)
            {
                continue;
            }

            if (decision.Approved)
            {
                approval.Approve();
            }
            else
            {
                approval.Reject(decision.Reason);
            }
        }
    }
}
