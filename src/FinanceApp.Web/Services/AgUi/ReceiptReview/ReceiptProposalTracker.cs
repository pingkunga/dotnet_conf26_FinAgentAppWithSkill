using System.Text.Json;
using FinanceApp.Skills.ReceiptOcr;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.ReceiptReview;

/// <summary>What the page learned from a read_receipt result: a proposal to review, or the reason there is none.</summary>
public readonly record struct ReceiptObservation(ReceiptProposal? Proposal, string? Error);

/// <summary>
/// Page side of the receipt flow. The page's state mapper sees each streamed update's contents; a tool RESULT carries only the
/// call id, so this remembers which calls were read_receipt and turns the matching result into a proposal. Anything it does not
/// recognise is ignored (never thrown): the result is model-adjacent data, not something to trust.
/// </summary>
public sealed class ReceiptProposalTracker
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly HashSet<string> _readCalls = [];

    public void Reset() => _readCalls.Clear();

    /// <summary>Returns an observation when one of <paramref name="contents"/> is the result of a read_receipt call, otherwise null.</summary>
    public ReceiptObservation? Observe(IEnumerable<AIContent> contents)
    {
        foreach (var content in contents)
        {
            switch (content)
            {
                case FunctionCallContent call when call.Name == ReceiptReviewNames.ReadName:
                    _readCalls.Add(call.CallId);
                    break;
                case FunctionResultContent result when _readCalls.Remove(result.CallId):
                    return Parse(result.Result);
            }
        }

        return null;
    }

    internal static ReceiptObservation Parse(object? result)
    {
        try
        {
            var element = result is JsonElement e ? e : JsonSerializer.SerializeToElement(result, Web);
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } text)
            {
                element = JsonElement.Parse(text);   // some stacks hand the result over as JSON text
            }

            var response = element.Deserialize<ReceiptReadResponse>(Web);
            if (response?.Receipt is { } proposal && proposal.Amount > 0)
            {
                return new(Cap(proposal), null);
            }

            return new(null, string.IsNullOrWhiteSpace(response?.Error) ? "The receipt could not be read." : Short(response.Error));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return new(null, "The receipt could not be read.");
        }
    }

    // The proposal shows in a form the user edits; keep it bounded even if the server sent something odd.
    private static ReceiptProposal Cap(ReceiptProposal p) => new()
    {
        Vendor = Short(p.Vendor, ReceiptCommit.MaxVendorChars),
        Amount = p.Amount,
        Date = Short(p.Date, 10),
        Category = Short(p.Category, 50),
        Currency = Short(p.Currency, 3),
        Note = Short(p.Note, 200),
    };

    private static string Short(string? text, int max = 200)
    {
        var cleaned = new string((text ?? "").Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }
}
