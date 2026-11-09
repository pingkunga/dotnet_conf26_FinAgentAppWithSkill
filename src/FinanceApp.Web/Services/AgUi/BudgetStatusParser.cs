using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

public enum BudgetLevel
{
    Ok,
    Near,
    Over,
}

/// <summary>One category line of a budget status. <see cref="Spent"/> and <see cref="Limit"/> are shown exactly as the tool formatted them.</summary>
public sealed record BudgetStatusRow(string Category, string Spent, string Limit, decimal Percent, BudgetLevel Level);

/// <summary>
/// Reads the result of the budgeting skill's <c>check_budget_status</c> script (one line per category:
/// <c>Groceries: $120.00 / $400.00 (30%) [NEAR]</c>) so /agui-chat can draw progress bars from the server's own numbers,
/// not from anything the model wrote. Pure functions; whatever does not match gives <c>false</c> and the page keeps its plain display.
/// </summary>
public static class BudgetStatusParser
{
    private static readonly Regex RowPattern = new(
        @"^(?<cat>.+): (?<spent>.+?) / (?<limit>.+?) \((?<pct>-?\d+(?:\.\d+)?)%\)(?: \[(?<flag>OVER|NEAR)\])?$",
        RegexOptions.CultureInvariant);

    /// <summary>True only when EVERY non-empty line is a budget row (so a message such as "No budgets set" is not mistaken for one).</summary>
    public static bool TryParse(string? text, out IReadOnlyList<BudgetStatusRow> rows)
    {
        var parsed = new List<BudgetStatusRow>();
        rows = parsed;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = RowPattern.Match(line);
            if (!match.Success)
            {
                parsed.Clear();
                return false;
            }

            var level = match.Groups["flag"].Value switch
            {
                "OVER" => BudgetLevel.Over,
                "NEAR" => BudgetLevel.Near,
                _ => BudgetLevel.Ok,
            };
            parsed.Add(new BudgetStatusRow(
                match.Groups["cat"].Value,
                match.Groups["spent"].Value,
                match.Groups["limit"].Value,
                decimal.Parse(match.Groups["pct"].Value, CultureInfo.InvariantCulture),
                level));
        }

        return parsed.Count > 0;
    }

    /// <summary>True when the tool call is <c>run_skill_script</c> for budgeting/check_budget_status. Names are compared as text only.</summary>
    public static bool IsBudgetStatusCall(object? arguments)
    {
        if (arguments is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && Text(doc.RootElement, "skillName") == "budgeting"
                && Text(doc.RootElement, "scriptName") == "check_budget_status";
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

    /// <summary>The text of a tool result, whether it arrives as a <see cref="FunctionResultContent"/>, a JSON string or a plain string.</summary>
    public static string? ResultText(object? result)
    {
        var value = result is FunctionResultContent function ? function.Result : result;
        var text = value switch
        {
            null => null,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            _ => value.ToString(),
        };

        return UnwrapJsonString(text);
    }

    /// <summary>
    /// A string result crosses the AG-UI protocol as JSON, so the client gets <c>"Groceries: $5.00 ..."</c> with the quotes
    /// (and <c>\n</c> as two characters) around it. Undo that; anything that is not a JSON string is returned as it is.
    /// </summary>
    private static string? UnwrapJsonString(string? text)
    {
        if (text is not { Length: >= 2 } || text[0] != '"' || text[^1] != '"')
        {
            return text;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(text) ?? text;
        }
        catch (JsonException)
        {
            return text;
        }
    }
}
