using System.Globalization;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>The budgeting skill's <c>check_budget_status</c>: one progress bar per category.</summary>
public sealed class BudgetStatusAdapter : ISkillCardAdapter
{
    public bool Accepts(FunctionCallContent call) => BudgetStatusParser.IsBudgetStatusCall(call.Arguments);

    public CardModel? Read(FunctionCallContent call, string? resultText)
        => BudgetStatusParser.TryParse(resultText, out var rows) ? ToCard(rows) : null;

    public static ProgressModel ToCard(IReadOnlyList<BudgetStatusRow> rows)
        => new("Budget status", rows.Select(row => new ProgressRow(
            row.Category,
            $"{row.Spent} / {row.Limit} · {row.Percent.ToString("0.##", CultureInfo.CurrentCulture)}%",
            row.Percent,
            row.Level == BudgetLevel.Over ? CardLevel.Error : row.Level == BudgetLevel.Near ? CardLevel.Warning : CardLevel.Ok,
            row.Level == BudgetLevel.Over ? "OVER" : row.Level == BudgetLevel.Near ? "NEAR" : null)).ToList());
}

/// <summary>The savings-calculator's <c>months-to-target.py</c>: balance by month against the target, as a line chart.</summary>
public sealed class SavingsProjectionAdapter : ISkillCardAdapter
{
    public bool Accepts(FunctionCallContent call) => MonthsToTargetParser.IsMonthsToTargetCall(call.Arguments);

    public CardModel? Read(FunctionCallContent call, string? resultText)
        => MonthsToTargetParser.TryRead(call.Arguments, resultText, out var chart) ? ToCard(chart) : null;

    public static LineChartModel ToCard(MonthsToTargetChart chart)
        => new(
            "Savings projection",
            $"{chart.Months} months to reach {chart.Target:N2} · balance then {chart.FinalBalance:N2}",
            chart.Labels,
            [new LineSeries("Balance", chart.Balance), new LineSeries("Target", chart.TargetLine)],
            "Horizontal axis: month");
}

public static class SkillCardServiceExtensions
{
    /// <summary>The skills that have a card. To give another skill a card, add its adapter here (nothing in the page changes).</summary>
    public static IServiceCollection AddSkillCards(this IServiceCollection services)
    {
        services.AddSingleton<ISkillCardAdapter, BudgetStatusAdapter>();
        services.AddSingleton<ISkillCardAdapter, SavingsProjectionAdapter>();
        return services;
    }
}
