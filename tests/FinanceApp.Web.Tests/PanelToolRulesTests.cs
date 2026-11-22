using FinanceApp.Web.Services.AgUi.Draft;

namespace FinanceApp.Web.Tests;

public class PanelToolRulesTests
{
    [Theory]
    [InlineData(SidePanel.Transactions)]
    [InlineData(SidePanel.Receipts)]
    public void Open_WhenClosed_Opens(SidePanel panel)
    {
        var d = PanelToolRules.Decide(panel, wantOpen: true, isOpen: false, formLocked: false, proposalPending: false);

        Assert.Equal(PanelAction.Open, d.Action);
    }

    [Theory]
    [InlineData(SidePanel.Transactions)]
    [InlineData(SidePanel.Receipts)]
    public void Open_WhenAlreadyOpen_ChangesNothingAndSaysSo(SidePanel panel)
    {
        var d = PanelToolRules.Decide(panel, wantOpen: true, isOpen: true, formLocked: true, proposalPending: true);

        Assert.Equal(PanelAction.None, d.Action);
        Assert.Contains("already open", d.Message);
    }

    [Theory]
    [InlineData(SidePanel.Transactions)]
    [InlineData(SidePanel.Receipts)]
    public void Close_WhenAlreadyClosed_ChangesNothingAndSaysSo(SidePanel panel)
    {
        var d = PanelToolRules.Decide(panel, wantOpen: false, isOpen: false, formLocked: false, proposalPending: false);

        Assert.Equal(PanelAction.None, d.Action);
        Assert.Contains("already closed", d.Message);
    }

    [Fact]
    public void CloseTransactions_WhileTheFormWaitsForAnApproval_IsRefused()
    {
        var d = PanelToolRules.Decide(SidePanel.Transactions, wantOpen: false, isOpen: true, formLocked: true, proposalPending: false);

        Assert.Equal(PanelAction.None, d.Action);
        Assert.Contains("Not closed", d.Message);
    }

    [Fact]
    public void CloseReceipts_WhileAProposalIsUnderReview_IsRefused()
    {
        var d = PanelToolRules.Decide(SidePanel.Receipts, wantOpen: false, isOpen: true, formLocked: false, proposalPending: true);

        Assert.Equal(PanelAction.None, d.Action);
        Assert.Contains("Not closed", d.Message);
    }

    [Fact]
    public void CloseTransactions_IgnoresAPendingReceiptProposal_AndTheOtherWayRound()
    {
        var transactions = PanelToolRules.Decide(SidePanel.Transactions, wantOpen: false, isOpen: true, formLocked: false, proposalPending: true);
        var receipts = PanelToolRules.Decide(SidePanel.Receipts, wantOpen: false, isOpen: true, formLocked: true, proposalPending: false);

        Assert.Equal(PanelAction.Close, transactions.Action);
        Assert.Equal(PanelAction.Close, receipts.Action);
    }

    [Fact]
    public void ToolNames_AreDistinctAndWithoutSpaces()
    {
        var names = new[]
        {
            PanelToolRules.OpenTransactionsName, PanelToolRules.CloseTransactionsName,
            PanelToolRules.OpenReceiptsName, PanelToolRules.CloseReceiptsName,
        };

        Assert.Equal(4, names.Distinct().Count());
        Assert.All(names, n => Assert.DoesNotContain(' ', n));
    }
}
