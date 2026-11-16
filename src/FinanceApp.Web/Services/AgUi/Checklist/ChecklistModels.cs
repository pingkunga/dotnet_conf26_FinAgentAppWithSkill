using System.ComponentModel;
using System.Text.Json;

namespace FinanceApp.Web.Services.AgUi.Checklist;

/// <summary>One line of the monthly checklist. <see cref="Status"/> is always one of <see cref="ChecklistDefaults.Statuses"/>.</summary>
public sealed class ChecklistStep
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = ChecklistDefaults.Todo;
    public string Note { get; set; } = "";

    /// <summary>True for a step only the user can do (the agent may not tick it).</summary>
    public bool UserOnly { get; set; }
}

/// <summary>
/// The shared checklist state. It holds NO user id and nothing about a user's data: the step list is fixed on the server,
/// and the agent can only change a step's status and note.
/// </summary>
public sealed class ChecklistState
{
    public string Month { get; set; } = "";
    public List<ChecklistStep> Steps { get; set; } = [];
}

public static class ChecklistDefaults
{
    public const string Todo = "todo";
    public const string Doing = "doing";
    public const string Done = "done";
    public const string Skipped = "skipped";

    public static readonly string[] Statuses = [Todo, Doing, Done, Skipped];

    // The server owns this list: the model never invents steps and never sends a JSON Patch path.
    private static readonly (string Id, string Title, bool UserOnly)[] Steps =
    [
        ("budgets", "Review this month's budgets", false),
        ("transactions", "Check this month's transactions", false),
        ("goals", "Contribute to savings goals", false),
        ("fx", "Convert foreign-currency amounts (if any)", false),
        ("receipts", "Upload receipts you still have (done on the Receipts page)", true),
    ];

    public static IReadOnlyList<string> AgentStepIds => [.. Steps.Where(s => !s.UserOnly).Select(s => s.Id)];

    public static ChecklistState ForMonth(DateOnly today) => new()
    {
        Month = $"{today.Year:D4}-{today.Month:D2}",
        Steps = [.. Steps.Select(s => new ChecklistStep { Id = s.Id, Title = s.Title, UserOnly = s.UserOnly })],
    };

    /// <summary>Index of a step the agent may change, or -1 (unknown id, or a step only the user can do).</summary>
    public static int IndexOfAgentStep(string? stepId)
    {
        var i = Array.FindIndex(Steps, s => string.Equals(s.Id, stepId?.Trim(), StringComparison.OrdinalIgnoreCase));
        return i < 0 || Steps[i].UserOnly ? -1 : i;
    }
}

public static class ChecklistTools
{
    public const string StartName = "start_checklist";
    public const string SetStepName = "set_checklist_step";

    public const int MaxNoteChars = 120;

    [Description("Start the user's monthly checklist and show it to them. The steps are fixed; call this once, at the start.")]
    public static ChecklistState StartChecklist() => ChecklistDefaults.ForMonth(DateOnly.FromDateTime(DateTime.Now));

    [Description("Set the status of ONE checklist step. stepId is one of: budgets, transactions, goals, fx. "
        + "status is one of: todo, doing, done, skipped. note is an optional short result, e.g. 'Groceries 82% used'.")]
    public static JsonElement SetChecklistStep(string stepId, string status, string? note = null)
    {
        var index = ChecklistDefaults.IndexOfAgentStep(stepId);
        var normalized = status?.Trim().ToLowerInvariant();
        if (index < 0 || normalized is null || !ChecklistDefaults.Statuses.Contains(normalized))
        {
            // Rejected: an empty patch changes nothing. The model is never allowed to name a path or a step the server did not list.
            return JsonSerializer.SerializeToElement(Array.Empty<object>());
        }

        return JsonSerializer.SerializeToElement(new object[]
        {
            new { op = "replace", path = $"/steps/{index}/status", value = normalized },
            new { op = "replace", path = $"/steps/{index}/note", value = CleanNote(note) },
        });
    }

    /// <summary>Model text is untrusted: strip control characters, bound the length. It is shown as plain text, never as markup.</summary>
    public static string CleanNote(string? note)
    {
        if (string.IsNullOrEmpty(note))
        {
            return "";
        }

        var cleaned = new string(note.Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();
        return cleaned.Length > MaxNoteChars ? cleaned[..MaxNoteChars] : cleaned;
    }
}

/// <summary>
/// Applies the server's STATE_DELTA to the client's copy. The package does not do this: a delta reaches the state mapper
/// and changes nothing unless the app applies it (docs/AGUI_Spike4a §20). Only what the server really sends is supported:
/// <c>replace</c> on <c>/steps/{n}/status</c> or <c>/steps/{n}/note</c>. Anything else is ignored, never thrown.
/// </summary>
public static class ChecklistDelta
{
    /// <summary>Returns the state with the delta applied, or the same state when there is nothing to apply to.</summary>
    public static ChecklistState Apply(ChecklistState? state, JsonElement delta)
    {
        // A delta that arrives before the first snapshot has nothing to change.
        if (state is null || state.Steps.Count == 0 || delta.ValueKind != JsonValueKind.Array)
        {
            return state ?? new ChecklistState();
        }

        var next = new ChecklistState
        {
            Month = state.Month,
            Steps = [.. state.Steps.Select(s => new ChecklistStep { Id = s.Id, Title = s.Title, Status = s.Status, Note = s.Note, UserOnly = s.UserOnly })],
        };

        foreach (var op in delta.EnumerateArray())
        {
            if (op.ValueKind != JsonValueKind.Object
                || !TryString(op, "op", out var kind) || kind != "replace"
                || !TryString(op, "path", out var path)
                || !op.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var parts = path!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[0] != "steps" || !int.TryParse(parts[1], out var i) || i < 0 || i >= next.Steps.Count)
            {
                continue;
            }

            var text = value.GetString() ?? "";
            if (parts[2] == "status" && ChecklistDefaults.Statuses.Contains(text))
            {
                next.Steps[i].Status = text;
            }
            else if (parts[2] == "note")
            {
                next.Steps[i].Note = ChecklistTools.CleanNote(text);
            }
        }

        return next;
    }

    private static bool TryString(JsonElement obj, string name, out string? value)
    {
        value = obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        return value is not null;
    }
}
