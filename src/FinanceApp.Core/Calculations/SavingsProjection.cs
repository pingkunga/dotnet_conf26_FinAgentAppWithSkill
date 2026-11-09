namespace FinanceApp.Core.Calculations;

/// <summary>
///  Provides calculations for projecting the balance of a savings plan over time.
/// </summary>
public static class SavingsProjection
{
    /// <summary>The longest plan considered, in months (100 years), as in <c>months-to-target.py</c>.</summary>
    public const int MaxMonths = 1200;

    /// <summary>
    /// Calculates the month-by-month balance of a savings plan until the target is reached or the maximum number of months is exceeded.
    /// </summary>
    /// <param name="current">The current balance of the savings plan.</param>
    /// <param name="monthlyContribution">The amount contributed to the savings plan each month.</param>
    /// <param name="annualRatePct">The annual interest rate as a percentage.</param>
    /// <param name="target">The target balance to reach.</param>
    /// <returns>A list of balances for each month, or <c>null</c> if the target is not reached within the maximum number of months.</returns>  
    public static IReadOnlyList<double>? Series(double current, double monthlyContribution, double annualRatePct, double target)
    {
        var monthlyRate = annualRatePct / 100.0 / 12.0;
        var balances = new List<double> { current };
        var balance = current;

        while (balance < target)
        {
            if (balances.Count - 1 >= MaxMonths)
            {
                return null;
            }

            balance = (balance + monthlyContribution) * (1 + monthlyRate);
            balances.Add(balance);
        }

        return balances;
    }
}
