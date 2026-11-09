using System.Text.Json;
using FinanceApp.Core.Calculations;
using FinanceApp.Web.Services.AgUi;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Tests;

/// <summary>
/// The "Savings projection" card draws the months-to-target script's plan month by month. The series is recomputed from the call's
/// own arguments, and drawn only when it matches what the script reported.
/// </summary>
public sealed class MonthsToTargetParserTests
{
    private static Dictionary<string, object?> Call(params string[] values) => new()
    {
        ["skillName"] = "savings-calculator",
        ["scriptName"] = "scripts/months-to-target.py",
        ["arguments"] = values,
    };

    private static string Result(string[] args, out int months)
    {
        var series = SavingsProjection.Series(double.Parse(args[0]), double.Parse(args[1]), double.Parse(args[2]), double.Parse(args[3]))!;
        months = series.Count - 1;
        return $"Months needed to reach {double.Parse(args[3]):F2}: {months} (balance then: {series[^1]:F2})";
    }

    [Fact]
    public void SavingsProjection_MatchesHandComputedPlans()
    {
        // No growth: 5000 a month to 840000 is exactly 168 months, and the last point is the target.
        var flat = SavingsProjection.Series(0, 5000, 0, 840_000)!;
        Assert.Equal(169, flat.Count);
        Assert.Equal(0, flat[0]);
        Assert.Equal(840_000, flat[^1], 6);

        // Rounds up to whole months: 2500 at 1000 a month needs 3.
        Assert.Equal(4, SavingsProjection.Series(0, 1000, 0, 2500)!.Count);

        // Already there: only the starting value.
        Assert.Equal([1000d], SavingsProjection.Series(1000, 100, 5, 1000));

        // Never gets there.
        Assert.Null(SavingsProjection.Series(0, 0, 0, 100));
        Assert.Null(SavingsProjection.Series(0, 1, 0, 1_000_000));   // would take far more than 100 years
    }

    [Fact]
    public void TryRead_BuildsTheChartFromTheCallAndAMatchingResult()
    {
        string[] args = ["0", "5000", "0", "840000"];
        var result = Result(args, out var months);

        Assert.True(MonthsToTargetParser.TryRead(Call(args), result, out var chart));

        Assert.Equal(168, months);
        Assert.Equal(168, chart.Months);
        Assert.Equal(840_000, chart.FinalBalance, 2);
        Assert.Equal(840_000, chart.Target);
        Assert.Equal(chart.Labels.Count, chart.Balance.Count);
        Assert.Equal(chart.Labels.Count, chart.TargetLine.Count);
        Assert.All(chart.TargetLine, v => Assert.Equal(840_000, v));
        Assert.Equal("0", chart.Labels[0]);
        Assert.Equal("168", chart.Labels[^1]);                 // the last month is always drawn
        Assert.Equal(840_000, chart.Balance[^1], 2);
        Assert.InRange(chart.Labels.Count, 2, MonthsToTargetParser.MaxPoints);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(5, 6)]
    [InlineData(39, 40)]
    [InlineData(40, 40)]
    [InlineData(168, 40)]
    [InlineData(1200, 40)]
    public void PickMonths_KeepsAtMostTheMaximumAndAlwaysTheEnds(int months, int expectedAtMost)
    {
        var picked = MonthsToTargetParser.PickMonths(months);

        Assert.True(picked.Count <= expectedAtMost, $"{picked.Count} points for {months} months");
        Assert.Equal(0, picked[0]);
        Assert.Equal(months, picked[^1]);
        Assert.Equal(picked.OrderBy(m => m).Distinct().ToList(), picked);   // increasing, no repeats
    }

    [Fact]
    public void TryRead_WorksWithJsonElementArgumentsAndAJsonEncodedResult()
    {
        string[] args = ["1000", "300", "6", "20000"];
        var result = Result(args, out _);
        var encoded = JsonSerializer.Serialize(result);        // what a string result looks like after the AG-UI protocol

        var element = JsonSerializer.SerializeToElement(Call(args));

        Assert.True(MonthsToTargetParser.TryRead(element, BudgetStatusParser.ResultText(new FunctionResultContent("c", encoded)), out var chart));
        Assert.Equal(55, chart.Months);
    }

    [Fact]
    public void TryRead_AcceptsNumbersAsArguments()
    {
        var call = new Dictionary<string, object?>
        {
            ["skillName"] = "savings-calculator",
            ["scriptName"] = "scripts/months-to-target.py",
            ["arguments"] = new object[] { 0, 5000, 0, 840000 },
        };

        Assert.True(MonthsToTargetParser.TryRead(call, "Months needed to reach 840000.00: 168 (balance then: 840000.00)", out _));
    }

    [Theory]
    [InlineData("Error: the target is not reached within 100 years (1200 months) at this contribution and rate. The monthly contribution needs to increase.")]
    [InlineData("Months needed to reach 840000.00: 0 (balance then: 840000.00)")]       // already there: nothing to draw
    [InlineData("Months needed to reach 840000.00: 167 (balance then: 835000.00)")]      // the script and the chart disagree
    [InlineData("Months needed to reach 840000.00: 168 (balance then: 999999.00)")]
    [InlineData("whatever the model wrote")]
    [InlineData("")]
    [InlineData(null)]
    public void TryRead_RefusesAResultThatDoesNotMatchTheCall(string? result)
        => Assert.False(MonthsToTargetParser.TryRead(Call("0", "5000", "0", "840000"), result, out _));

    [Fact]
    public void TryRead_RefusesOtherCallsAndBadArguments()
    {
        const string result = "Months needed to reach 840000.00: 168 (balance then: 840000.00)";
        var other = Call("0", "5000", "0", "840000");
        other["scriptName"] = "scripts/project-savings.py";
        var otherSkill = Call("0", "5000", "0", "840000");
        otherSkill["skillName"] = "budgeting";

        Assert.False(MonthsToTargetParser.TryRead(other, result, out _));
        Assert.False(MonthsToTargetParser.TryRead(otherSkill, result, out _));
        Assert.False(MonthsToTargetParser.TryRead(Call("0", "5000", "0"), result, out _));                 // three arguments
        Assert.False(MonthsToTargetParser.TryRead(Call("0", "five thousand", "0", "840000"), result, out _));
        Assert.False(MonthsToTargetParser.TryRead(Call("0", "5000", "0", "NaN"), result, out _));
        Assert.False(MonthsToTargetParser.TryRead(null, result, out _));
        Assert.False(MonthsToTargetParser.TryRead("savings-calculator", result, out _));
        Assert.False(MonthsToTargetParser.IsMonthsToTargetCall(other));
        Assert.True(MonthsToTargetParser.IsMonthsToTargetCall(Call("0", "5000", "0", "840000")));
    }
}
