using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Draft;

/// <summary>
/// The shared "transaction draft". Deliberately has NO user id: nothing the client sends in its state can ever
/// name a user, because the server never reads one from there (identity comes only from the validated token).
/// </summary>
public sealed class Draft
{
    public decimal Amount { get; set; }
    public string Category { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class DraftResponse
{
    public Draft Draft { get; set; } = new();
}

public static class DraftTools
{
    public const string UpdateDraftName = "update_draft";
    public const string SetFilterName = "set_filter";
    public const string ClearFilterName = "clear_filter";

    [Description("Create or replace the shared transaction draft shown to the user.")]
    public static DraftResponse UpdateDraft([Description("The complete draft")] Draft draft)
        => new() { Draft = DraftSanitizer.Clean(draft) };

    /// <summary>
    /// Server-side copy of the client's set_filter schema (declaration only, never invoked here). The spike found
    /// the client-declared schema can reach the model empty after the first request; declaring it here keeps the
    /// enum visible to the model on every request.
    /// </summary>
    public static AIFunctionDeclaration SetFilterDeclaration() =>
        AIFunctionFactory.CreateDeclaration(
            SetFilterName,
            "Show only one category in the Transactions table (runs in the user's UI).",
            JsonDocument.Parse(
                "{\"type\":\"object\",\"properties\":{\"category\":{\"type\":\"string\",\"enum\":[\"Food\",\"Transport\",\"Fun\"]}},\"required\":[\"category\"]}")
                .RootElement.Clone());
}

/// <summary>
/// Client state is untrusted input. We never forward the raw JSON to the model: we parse the three fields we know,
/// bound their size, strip control characters, and rebuild the text ourselves. Anything else is ignored.
/// </summary>
public static class DraftSanitizer
{
    public const int MaxRawStateChars = 4096;
    public const int MaxCategoryChars = 50;
    public const int MaxNoteChars = 200;
    private const decimal MaxAmount = 1_000_000_000m;

    public static Draft Clean(Draft draft) => new()
    {
        Amount = draft.Amount is < 0 or > MaxAmount ? 0 : draft.Amount,
        Category = Limit(draft.Category, MaxCategoryChars),
        Note = Limit(draft.Note, MaxNoteChars),
    };

    /// <summary>Returns null when the state is missing, too large, or not the expected shape.</summary>
    public static Draft? TryRead(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object || state.GetRawText().Length > MaxRawStateChars)
        {
            return null;
        }

        if (!TryGet(state, "draft", out var draft) || draft.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new Draft();
        if (TryGet(draft, "amount", out var amount) && amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var a))
        {
            result.Amount = a;
        }
        if (TryGet(draft, "category", out var category) && category.ValueKind == JsonValueKind.String)
        {
            result.Category = category.GetString() ?? "";
        }
        if (TryGet(draft, "note", out var note) && note.ValueKind == JsonValueKind.String)
        {
            result.Note = note.GetString() ?? "";
        }

        return Clean(result);
    }

    private static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string Limit(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var cleaned = new string(text.Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }
}
