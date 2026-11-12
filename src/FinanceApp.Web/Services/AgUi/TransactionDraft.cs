using System.Globalization;
using System.Text.Json;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// The fields of a pending <c>budgeting · add_transaction</c> call, read from the approval block's arguments so the side panel can
/// show them in its form. Everything is read as text from what the model sent and is only ever DISPLAYED: the write that happens on
/// Approve is the call the server held back, never this draft and never the form (the user's own Save is a separate repository call).
/// </summary>
public sealed record TransactionDraft(decimal Amount, string CategoryName, string? Description, DateOnly? OccurredOn)
{
    public static bool TryRead(object? arguments, out TransactionDraft draft)
    {
        draft = default!;
        if (arguments is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Text(root, "skillName") != "budgeting"
                || Text(root, "scriptName") != "add_transaction"
                || !root.TryGetProperty("arguments", out var args)
                || args.ValueKind != JsonValueKind.Object
                || !ReadAmount(args, "amount", out var amount)
                || Text(args, "categoryName") is not { Length: > 0 } category)
            {
                return false;
            }

            DateOnly? date = DateOnly.TryParse(Text(args, "occurredOn"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            draft = new TransactionDraft(amount, category, Text(args, "description"), date);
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

    private static bool ReadAmount(JsonElement obj, string name, out decimal amount)
    {
        amount = 0;
        if (!obj.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDecimal(out amount),
            JsonValueKind.String => decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount),
            _ => false,
        };
    }
}
