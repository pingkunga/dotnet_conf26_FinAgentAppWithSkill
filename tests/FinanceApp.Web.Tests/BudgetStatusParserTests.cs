using System.Text.Json;
using FinanceApp.Core.Formatting;
using FinanceApp.Web.Services.AgUi;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Tests;

/// <summary>
/// /agui-chat draws progress bars from the budgeting skill's <c>check_budget_status</c> result. The lines below are built the
/// way <c>BudgetSkill.CheckBudgetStatusAsync</c> builds them (CurrencyFormatter + "(NN%) [FLAG]").
/// </summary>
public sealed class BudgetStatusParserTests
{
    private static string Line(string category, decimal spent, decimal limit, string currency, string percent, string flag = "")
        => $"{category}: {CurrencyFormatter.Format(spent, currency)} / {CurrencyFormatter.Format(limit, currency)} ({percent}%){flag}";

    [Fact]
    public void TryParse_ReadsEveryCategoryWithItsLevel()
    {
        var text = string.Join('\n',
            Line("Groceries", 120m, 400m, "USD", "30"),
            Line("Dining", 1_800m, 2_000m, "THB", "90", " [NEAR]"),
            Line("Fun", 55.5m, 40m, "EUR", "139", " [OVER]"));

        Assert.True(BudgetStatusParser.TryParse(text, out var rows));

        Assert.Equal(3, rows.Count);
        Assert.Equal(new BudgetStatusRow("Groceries", "$120.00", "$400.00", 30m, BudgetLevel.Ok), rows[0]);
        Assert.Equal(new BudgetStatusRow("Dining", "฿1,800.00", "฿2,000.00", 90m, BudgetLevel.Near), rows[1]);
        Assert.Equal(new BudgetStatusRow("Fun", "€55.50", "€40.00", 139m, BudgetLevel.Over), rows[2]);   // over 100% keeps its real value
    }

    [Fact]
    public void TryParse_CategoryNameMayContainAColon()
    {
        Assert.True(BudgetStatusParser.TryParse(Line("Home: rent", 500m, 800m, "USD", "63"), out var rows));

        Assert.Equal("Home: rent", Assert.Single(rows).Category);
        Assert.Equal("$500.00", rows[0].Spent);
    }

    [Theory]
    [InlineData("No budgets set for 2026-11.")]
    [InlineData("Error: something failed.")]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData(null)]
    public void TryParse_AnythingElse_IsNotABudgetStatus(string? text)
    {
        Assert.False(BudgetStatusParser.TryParse(text, out var rows));
        Assert.Empty(rows);
    }

    [Fact]
    public void TryParse_OneBadLineMakesTheWholeResultPlainText()
    {
        var text = Line("Groceries", 120m, 400m, "USD", "30") + "\nthe model added a sentence here";

        Assert.False(BudgetStatusParser.TryParse(text, out var rows));
        Assert.Empty(rows);
    }

    [Fact]
    public void IsBudgetStatusCall_AcceptsOnlyBudgetingCheckBudgetStatus()
    {
        var yes = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "check_budget_status" };
        var withExtras = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "check_budget_status", ["arguments"] = new Dictionary<string, object?> { ["periodMonth"] = null } };
        var otherScript = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "add_transaction" };
        var otherSkill = new Dictionary<string, object?> { ["skillName"] = "exchange-rates", ["scriptName"] = "check_budget_status" };

        Assert.True(BudgetStatusParser.IsBudgetStatusCall(yes));
        Assert.True(BudgetStatusParser.IsBudgetStatusCall(withExtras));
        Assert.True(BudgetStatusParser.IsBudgetStatusCall(JsonSerializer.SerializeToElement(yes)));
        Assert.False(BudgetStatusParser.IsBudgetStatusCall(otherScript));
        Assert.False(BudgetStatusParser.IsBudgetStatusCall(otherSkill));
        Assert.False(BudgetStatusParser.IsBudgetStatusCall(null));
        Assert.False(BudgetStatusParser.IsBudgetStatusCall("budgeting"));
        Assert.False(BudgetStatusParser.IsBudgetStatusCall(new Dictionary<string, object?> { ["skillName"] = 5 }));
    }

    [Fact]
    public void ResultText_UnwrapsTheShapesAToolResultCanHave()
    {
        Assert.Equal("a", BudgetStatusParser.ResultText("a"));
        Assert.Equal("a", BudgetStatusParser.ResultText(new FunctionResultContent("c", "a")));
        Assert.Equal("a", BudgetStatusParser.ResultText(new FunctionResultContent("c", JsonSerializer.SerializeToElement("a"))));
        Assert.Equal("a", BudgetStatusParser.ResultText(JsonSerializer.SerializeToElement("a")));
        Assert.Null(BudgetStatusParser.ResultText(null));
    }

    [Fact]
    public void ResultText_UndoesTheJsonEncodingTheAgUiProtocolAddsToAStringResult()
    {
        // What the client really receives for a string result: the quotes are part of the text, \n and ฿ are escapes.
        var line1 = Line("Groceries", 120m, 400m, "USD", "30");
        var line2 = Line("Dining", 1_800m, 2_000m, "THB", "90", " [NEAR]");
        var encoded = JsonSerializer.Serialize(line1 + "\n" + line2, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default });
        Assert.StartsWith("\"", encoded);
        Assert.Contains("\\n", encoded);

        var text = BudgetStatusParser.ResultText(new FunctionResultContent("c", encoded));

        Assert.Equal(line1 + "\n" + line2, text);
        Assert.True(BudgetStatusParser.TryParse(text, out var rows));
        Assert.Equal(2, rows.Count);
        Assert.Equal("฿1,800.00", rows[1].Spent);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"unterminated")]
    [InlineData("plain \"quoted\" text")]
    public void ResultText_LeavesTextThatIsNotAJsonStringAlone(string text)
        => Assert.Equal(text, BudgetStatusParser.ResultText(text));
}
