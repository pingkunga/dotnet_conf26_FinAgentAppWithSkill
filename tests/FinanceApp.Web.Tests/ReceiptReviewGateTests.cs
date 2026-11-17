using FinanceApp.Web.Services.AgUi.Chat;
using FinanceApp.Web.Services.AgUi.ReceiptReview;

namespace FinanceApp.Web.Tests;

/// <summary>The piece that keeps the run open while the user reviews a receipt, and the instruction text that names the tools it relies on.</summary>
public sealed class ReceiptReviewGateTests
{
    [Fact]
    public async Task WaitAsync_DoesNotReturnUntilTheUserDecides_ThenReturnsWhatWasDecided()
    {
        var gate = new ReceiptReviewGate();

        var waiting = gate.WaitAsync();

        Assert.True(gate.IsWaiting);
        Assert.False(waiting.IsCompleted);
        Assert.True(gate.Decide("accepted: recorded"));
        Assert.Equal("accepted: recorded", await waiting);
        Assert.False(gate.IsWaiting);
    }

    [Fact]
    public async Task OnlyTheFirstAnswerCounts_AndAnswerWithNothingWaitingIsRefused()
    {
        var gate = new ReceiptReviewGate();
        Assert.False(gate.Decide("accepted"));            // nothing is waiting yet

        var waiting = gate.WaitAsync();
        Assert.True(gate.Decide("rejected"));
        Assert.False(gate.Decide("accepted"));            // a second click cannot change the answer
        Assert.Equal("rejected", await waiting);
    }

    [Fact]
    public async Task ANewReviewReplacesAnOldOneThatWasNeverAnswered_AndCancelLetsTheRunEnd()
    {
        var gate = new ReceiptReviewGate();
        var first = gate.WaitAsync();

        var second = gate.WaitAsync();
        Assert.Equal("rejected", await first);             // the old one is not left hanging
        Assert.True(gate.IsWaiting);

        gate.Cancel();
        Assert.Equal("rejected", await second);
        Assert.False(gate.IsWaiting);
    }

    [Fact]
    public void TheChangedEventFiresWhenWaitingStartsAndEnds()
    {
        var gate = new ReceiptReviewGate();
        var changes = 0;
        gate.Changed += () => changes++;

        _ = gate.WaitAsync();
        gate.Decide("accepted");

        Assert.Equal(2, changes);
    }

    [Fact]
    public void TheInstructionsNameTheRealToolsAndSayTheEarlierReceiptRuleDoesNotApply()
    {
        var text = ChatAgentProvider.ReceiptInstructions;

        Assert.Contains(ReceiptReviewNames.ReadName, text);
        Assert.Contains(ReceiptReviewNames.AwaitReviewName, text);
        Assert.Contains("does not apply", text);
        Assert.Contains("Never call add_transaction for a receipt", text);
    }
}
