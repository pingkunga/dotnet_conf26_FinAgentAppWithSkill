using System.Text.Json;
using FinanceApp.Web.Services.AgUi;

namespace FinanceApp.Web.Tests;

/// <summary>
/// The side panel's form is filled from a pending add_transaction call's arguments. These are model output, so the parser must only
/// accept the one expected shape and never throw on anything else (the panel then simply stays empty and the card still asks).
/// </summary>
public sealed class TransactionDraftTests
{
    private static object Call(string skill, string script, object? args)
        => new Dictionary<string, object?> { ["skillName"] = skill, ["scriptName"] = script, ["arguments"] = args };

    [Fact]
    public void AnAddTransactionCall_ReadsTheFieldsForTheForm()
    {
        var ok = TransactionDraft.TryRead(Call("budgeting", "add_transaction",
            new Dictionary<string, object?> { ["amount"] = 120.5, ["categoryName"] = "Groceries", ["description"] = "lunch", ["occurredOn"] = "2026-11-10" }), out var draft);

        Assert.True(ok);
        Assert.Equal(120.5m, draft.Amount);
        Assert.Equal("Groceries", draft.CategoryName);
        Assert.Equal("lunch", draft.Description);
        Assert.Equal(new DateOnly(2026, 11, 10), draft.OccurredOn);
    }

    [Fact]
    public void ArgumentsThatArriveAsJson_AndAnAmountAsText_AreAccepted()
    {
        var json = JsonSerializer.Deserialize<JsonElement>("""{"skillName":"budgeting","scriptName":"add_transaction","arguments":{"amount":"45","categoryName":"Transport","occurredOn":null}}""");

        Assert.True(TransactionDraft.TryRead(json, out var draft));
        Assert.Equal(45m, draft.Amount);
        Assert.Null(draft.Description);
        Assert.Null(draft.OccurredOn);
    }

    [Theory]
    [InlineData("budgeting", "set_budget")]
    [InlineData("exchange-rates", "add_transaction")]
    public void AnotherScript_IsNotADraft(string skill, string script)
        => Assert.False(TransactionDraft.TryRead(Call(skill, script, new Dictionary<string, object?> { ["amount"] = 1, ["categoryName"] = "x" }), out _));

    [Fact]
    public void MissingOrOddArguments_AreNotADraft_AndNeverThrow()
    {
        Assert.False(TransactionDraft.TryRead(null, out _));
        Assert.False(TransactionDraft.TryRead("not an object", out _));
        Assert.False(TransactionDraft.TryRead(Call("budgeting", "add_transaction", null), out _));
        Assert.False(TransactionDraft.TryRead(Call("budgeting", "add_transaction", new object[] { 1, 2 }), out _));
        Assert.False(TransactionDraft.TryRead(Call("budgeting", "add_transaction", new Dictionary<string, object?> { ["amount"] = "lots", ["categoryName"] = "x" }), out _));
        Assert.False(TransactionDraft.TryRead(Call("budgeting", "add_transaction", new Dictionary<string, object?> { ["amount"] = 5 }), out _));
    }

    [Fact]
    public void AnUnreadableDate_LeavesTheDateEmpty_NotTheWholeDraft()
    {
        Assert.True(TransactionDraft.TryRead(Call("budgeting", "add_transaction",
            new Dictionary<string, object?> { ["amount"] = 5, ["categoryName"] = "Fun", ["occurredOn"] = "next tuesday" }), out var draft));
        Assert.Null(draft.OccurredOn);
    }
}
