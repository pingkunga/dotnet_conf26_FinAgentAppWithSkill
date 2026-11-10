using System.Text.Json;
using FinanceApp.Web.Services.AgUi;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Tests;

/// <summary>What the cards share: reading the script call behind a tool block, and the text of its result.</summary>
public sealed class ToolCallTests
{
    private static Dictionary<string, object?> Call(string skill, string script, params string[] args) => new()
    {
        ["skillName"] = skill,
        ["scriptName"] = script,
        ["arguments"] = args,
    };

    [Fact]
    public void ScriptCall_ReadsSkillScriptAndArguments_FromADictionaryOrAJsonElement()
    {
        var dictionary = Call("savings-calculator", "scripts/months-to-target.py", "0", "5000", "0", "840000");

        foreach (var arguments in new object[] { dictionary, JsonSerializer.SerializeToElement(dictionary) })
        {
            Assert.True(ScriptCall.TryRead(arguments, out var call));
            Assert.True(call.Is("savings-calculator", "scripts/months-to-target.py"));
            Assert.False(call.Is("budgeting", "scripts/months-to-target.py"));
            Assert.Equal(["0", "5000", "0", "840000"], call.Args.Select(a => a.GetString()));
        }
    }

    [Fact]
    public void ScriptCall_WithoutArguments_HasAnEmptyList()
    {
        var withoutList = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "check_budget_status" };
        var notAList = new Dictionary<string, object?> { ["skillName"] = "budgeting", ["scriptName"] = "check_budget_status", ["arguments"] = "x" };

        Assert.True(ScriptCall.TryRead(withoutList, out var a));
        Assert.Empty(a.Args);
        Assert.True(ScriptCall.TryRead(notAList, out var b));
        Assert.Empty(b.Args);
    }

    [Fact]
    public void ScriptCall_RefusesAnythingNotShapedLikeAScriptCall()
    {
        Assert.False(ScriptCall.TryRead(null, out _));
        Assert.False(ScriptCall.TryRead("budgeting", out _));
        Assert.False(ScriptCall.TryRead(new Dictionary<string, object?> { ["skillName"] = "budgeting" }, out _));
        Assert.False(ScriptCall.TryRead(new Dictionary<string, object?> { ["skillName"] = 5, ["scriptName"] = "x" }, out _));
    }

    [Fact]
    public void ResultText_UnwrapsTheShapesAToolResultCanHave()
    {
        Assert.Equal("a", ToolResultText.Of("a"));
        Assert.Equal("a", ToolResultText.Of(new FunctionResultContent("c", "a")));
        Assert.Equal("a", ToolResultText.Of(new FunctionResultContent("c", JsonSerializer.SerializeToElement("a"))));
        Assert.Equal("a", ToolResultText.Of(JsonSerializer.SerializeToElement("a")));
        Assert.Null(ToolResultText.Of(null));
    }

    [Fact]
    public void ResultText_UndoesTheJsonEncodingTheAgUiProtocolAddsToAStringResult()
    {
        // What the client really receives for a string result: the quotes are part of the text, \n and ฿ are escapes.
        const string plain = "Groceries: $120.00 / $400.00 (30%)\nDining: ฿1,800.00 / ฿2,000.00 (90%) [NEAR]";
        var encoded = JsonSerializer.Serialize(plain);
        Assert.StartsWith("\"", encoded);
        Assert.Contains("\\n", encoded);

        var text = ToolResultText.Of(new FunctionResultContent("c", encoded));

        Assert.Equal(plain, text);
        Assert.True(BudgetStatusParser.TryParse(text, out var rows));
        Assert.Equal(2, rows.Count);
        Assert.Equal("฿1,800.00", rows[1].Spent);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"unterminated")]
    [InlineData("plain \"quoted\" text")]
    public void ResultText_LeavesTextThatIsNotAJsonStringAlone(string text)
        => Assert.Equal(text, ToolResultText.Of(text));

    [Theory]
    [InlineData("run_skill_script", "budgeting", "check_budget_status", null, "budgeting · check_budget_status")]
    [InlineData("load_skill", "budgeting", null, null, "load skill budgeting")]
    [InlineData("read_skill_resource", "budgeting", null, "references/x.md", "read references/x.md (budgeting)")]
    [InlineData("read_skill_resource", "budgeting", null, null, "read_skill_resource")]     // not enough to name it: the tool name
    [InlineData("something_else", null, null, null, "something_else")]
    public void ToolLabel_NamesACallFromWhatItSays(string tool, string? skill, string? script, string? resource, string expected)
    {
        var arguments = new Dictionary<string, object?>();
        if (skill is not null) { arguments["skillName"] = skill; }
        if (script is not null) { arguments["scriptName"] = script; }
        if (resource is not null) { arguments["resourceName"] = resource; }

        Assert.Equal(expected, ToolLabel.Of(tool, arguments));
        Assert.Equal(expected, ToolLabel.Of(tool, System.Text.Json.JsonSerializer.SerializeToElement(arguments)));
    }

    [Fact]
    public void ToolLabel_WithNoArguments_IsTheToolName_AndDescribeIsShort()
    {
        Assert.Equal("load_skill", ToolLabel.Of("load_skill", null));
        Assert.Equal("tool", ToolLabel.Of(null, null));
        Assert.Equal("", ToolLabel.Describe(null));
        Assert.True(ToolLabel.Describe(new Dictionary<string, object?> { ["x"] = new string('a', 1000) }).Length <= 303);
    }
}
