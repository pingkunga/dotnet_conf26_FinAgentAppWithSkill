using System.ComponentModel;
using System.Text.Json;
using FinanceApp.AI;
using FinanceApp.Skills.ReceiptOcr;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.ReceiptReview;

/// <summary>The receipt part of the page's shared state. No user id: identity is never part of the state.</summary>
public sealed class ReceiptSlice
{
    /// <summary>The receipt the user picked in the Receipts panel. The server looks it up as THIS user's receipt, so a forged id is "not found".</summary>
    public Guid? SelectedId { get; set; }

    /// <summary>What the assistant read, while the user reviews it. Shown and edited on the page; the server never reads it back.</summary>
    public ReceiptProposal? Proposal { get; set; }
}

public sealed class ReceiptReadResponse
{
    public ReceiptProposal? Receipt { get; set; }
    public string? Error { get; set; }
}

public static class ReceiptReviewNames
{
    public const string ReadName = "read_receipt";

    /// <summary>A frontend action declared by the page: the call waits until the user accepts or rejects the proposal.</summary>
    public const string AwaitReviewName = "await_receipt_review";

    /// <summary>Where the request's selected receipt id is kept for the tool (HttpContext.Items); never a tool argument.</summary>
    public const string SelectedItemKey = "agui.selectedReceiptId";
}

/// <summary>Client state is untrusted: only a well-formed GUID in receipt.selectedId is ever used, nothing else from it.</summary>
public static class ReceiptStateReader
{
    public static Guid? TryReadSelectedId(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var top in state.EnumerateObject())
        {
            if (!string.Equals(top.Name, "receipt", StringComparison.OrdinalIgnoreCase) || top.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var field in top.Value.EnumerateObject())
            {
                if (string.Equals(field.Name, "selectedId", StringComparison.OrdinalIgnoreCase)
                    && field.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(field.Value.GetString(), out var id) && id != Guid.Empty)
                {
                    return id;
                }
            }
        }

        return null;
    }
}

/// <summary>
/// The read_receipt tool for /agui-chat-advance. It takes NO argument: the receipt is the one the user selected on the page (kept in
/// <see cref="ReceiptReviewNames.SelectedItemKey"/> by the state wrapper), and it is read as the request's own user.
/// It proposes what to record and writes nothing; the user reviews it and the page records it.
/// </summary>
public sealed class ReceiptReviewTools(
    IServiceScopeFactory scopeFactory, IChatClient visionClient, IHttpContextAccessor httpContextAccessor, AiOptions ai, Func<Guid> resolveUserId)
{
    [Description("Read the receipt the user selected in the Receipts panel and show what it says so they can review and edit it on the page. "
        + "Takes no arguments. Nothing is saved by this call.")]
    public async Task<ReceiptReadResponse> ReadReceipt(CancellationToken cancellationToken = default)
    {
        if (httpContextAccessor.HttpContext?.Items[ReceiptReviewNames.SelectedItemKey] is not Guid receiptId)
        {
            return new() { Error = "The user has not selected a receipt in the Receipts panel." };
        }

        var result = await ReceiptReader.ReadAsync(visionClient, scopeFactory, resolveUserId(), receiptId, ai.SupportsVision, cancellationToken);
        return new() { Receipt = result.Proposal, Error = result.Error };
    }
}
