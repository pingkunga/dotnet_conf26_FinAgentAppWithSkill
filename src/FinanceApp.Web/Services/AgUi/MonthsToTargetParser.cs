using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinanceApp.Core.Calculations;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>What the "Savings projection" card draws: balance by month (thinned for long plans) against the target.</summary>
public sealed record MonthsToTargetChart(int Months, double FinalBalance, double Target, IReadOnlyList<string> Labels, IReadOnlyList<double> Balance, IReadOnlyList<double> TargetLine);

/// <summary>
/// Builds the chart of a savings-calculator <c>months-to-target.py</c> call. The script returns only the number of months; the
/// monthly series is recomputed here from the call's own arguments by the same rule (<see cref="SavingsProjection"/>), and
/// drawn ONLY when it agrees with the months and balance the script reported, so the chart can never show different numbers from
/// the skill's result. Pure functions; anything that does not fit gives <c>false</c> and the page keeps its plain display.
/// </summary>
public static class MonthsToTargetParser
{
    public const string SkillName = "savings-calculator";
    public const string ScriptName = "scripts/months-to-target.py";

    /// <summary>At most this many points are drawn; the last month is always one of them.</summary>
    public const int MaxPoints = 40;

    private static readonly Regex ResultPattern = new(
        @"^Months needed to reach (?<target>-?\d+(?:\.\d+)?): (?<months>\d+) \(balance then: (?<balance>-?\d+(?:\.\d+)?)\)$",
        RegexOptions.CultureInvariant);

    public static bool IsMonthsToTargetCall(object? arguments) => TryReadArguments(arguments, out _);

    public static bool TryRead(object? arguments, string? resultText, out MonthsToTargetChart chart)
    {
        chart = null!;
        if (!TryReadArguments(arguments, out var values) || resultText is null)
        {
            return false;
        }

        var match = ResultPattern.Match(resultText.Trim());
        if (!match.Success
            || !int.TryParse(match.Groups["months"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var months)
            || !double.TryParse(match.Groups["balance"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var reportedBalance)
            || months < 1)
        {
            return false;   // an error message, or "0 months" (already at the target): nothing to draw
        }

        var series = SavingsProjection.Series(values[0], values[1], values[2], values[3]);
        if (series is null || series.Count - 1 != months || Math.Abs(series[months] - reportedBalance) > 0.011)
        {
            return false;   // the script and the chart disagree: draw nothing rather than something different
        }

        var picked = PickMonths(months);
        chart = new MonthsToTargetChart(
            months,
            reportedBalance,
            values[3],
            picked.Select(m => m.ToString(CultureInfo.InvariantCulture)).ToList(),
            picked.Select(m => Math.Round(series[m], 2)).ToList(),
            picked.Select(_ => values[3]).ToList());
        return true;
    }

    /// <summary>Months 0..<paramref name="months"/>, thinned evenly to at most <see cref="MaxPoints"/> and always ending on the last one.</summary>
    public static IReadOnlyList<int> PickMonths(int months)
    {
        if (months + 1 <= MaxPoints)
        {
            return Enumerable.Range(0, months + 1).ToList();
        }

        var step = (int)Math.Ceiling(months / (double)(MaxPoints - 1));
        var picked = new List<int>();
        for (var m = 0; m < months; m += step)
        {
            picked.Add(m);
        }

        picked.Add(months);
        return picked;
    }

    private static bool TryReadArguments(object? arguments, out double[] values)
    {
        values = [];
        if (arguments is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Text(root, "skillName") != SkillName
                || Text(root, "scriptName") != ScriptName
                || !root.TryGetProperty("arguments", out var list)
                || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() != 4)
            {
                return false;
            }

            var parsed = new double[4];
            var i = 0;
            foreach (var item in list.EnumerateArray())
            {
                var ok = item.ValueKind switch
                {
                    JsonValueKind.String => double.TryParse(item.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[i]),
                    JsonValueKind.Number => item.TryGetDouble(out parsed[i]),
                    _ => false,
                };
                if (!ok || !double.IsFinite(parsed[i]))
                {
                    return false;
                }

                i++;
            }

            values = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
