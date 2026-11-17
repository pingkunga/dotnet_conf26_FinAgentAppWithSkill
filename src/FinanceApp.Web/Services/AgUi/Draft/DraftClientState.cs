namespace FinanceApp.Web.Services.AgUi.Draft;

/// <summary>Client-side shared state for /agui-draft. No user id: identity is never part of the state.</summary>
public sealed class DraftState
{
    public ClientDraft Draft { get; set; } = new();

    /// <summary>The Receipts panel's part (selected receipt, the proposal under review). Kept apart from the draft so each panel owns its own slice.</summary>
    public ReceiptReview.ReceiptSlice Receipt { get; set; } = new();
}

public sealed class ClientDraft
{
    public decimal Amount { get; set; }
    public string Category { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>Category enum for the set_filter frontend tool, so the tool schema itself rejects anything else.</summary>
public enum TxCategory { Food, Transport, Fun }
