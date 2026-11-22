namespace FinanceApp.Web.Services.AgUi.Draft;

public enum PanelAction
{
    None,
    Open,
    Close,
}

public enum SidePanel
{
    Transactions,
    Receipts,
}

/// <summary>What a panel tool should do, and what the model is told. Message is always set.</summary>
public readonly record struct PanelDecision(PanelAction Action, string Message);

/// <summary>
/// The four frontend tools that open and close the side panels of /agui-chat-advance. They take no arguments (a parameterless
/// frontend tool needs no duplicate server declaration, and the model has no value to get wrong). The decision is kept here, apart
/// from the page, so it can be tested: the model must never undo what the user is in the middle of deciding.
/// </summary>
public static class PanelToolRules
{
    public const string OpenTransactionsName = "open_transactions_panel";
    public const string CloseTransactionsName = "close_transactions_panel";
    public const string OpenReceiptsName = "open_receipts_panel";
    public const string CloseReceiptsName = "close_receipts_panel";

    /// <param name="panel">Which panel the tool is about.</param>
    /// <param name="wantOpen">True for an open tool, false for a close tool.</param>
    /// <param name="isOpen">Whether that panel is open now.</param>
    /// <param name="formLocked">The Transactions form is waiting for the user's answer to an approval card.</param>
    /// <param name="proposalPending">A receipt proposal is under the user's review.</param>
    public static PanelDecision Decide(SidePanel panel, bool wantOpen, bool isOpen, bool formLocked, bool proposalPending)
    {
        var label = panel == SidePanel.Transactions ? "Transactions" : "Receipts";

        if (wantOpen)
        {
            return isOpen
                ? new PanelDecision(PanelAction.None, $"The {label} panel is already open.")
                : new PanelDecision(PanelAction.Open, $"The {label} panel is open now.");
        }

        if (!isOpen)
        {
            return new PanelDecision(PanelAction.None, $"The {label} panel is already closed.");
        }

        if (panel == SidePanel.Transactions && formLocked)
        {
            return new PanelDecision(PanelAction.None,
                "Not closed: the form is waiting for the user's answer to the approval card in the chat.");
        }

        if (panel == SidePanel.Receipts && proposalPending)
        {
            return new PanelDecision(PanelAction.None,
                "Not closed: a receipt proposal is waiting for the user's review.");
        }

        return new PanelDecision(PanelAction.Close, $"The {label} panel is closed now.");
    }
}
