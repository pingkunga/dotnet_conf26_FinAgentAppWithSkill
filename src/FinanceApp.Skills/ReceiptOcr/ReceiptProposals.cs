using System.Globalization;
using FinanceApp.Core;
using FinanceApp.Core.Entities;
using FinanceApp.Core.Formatting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceApp.Skills.ReceiptOcr;

/// <summary>
/// What the model read from a receipt, as something to REVIEW. Nothing is recorded yet: the user edits it and decides.
/// Strings and a plain decimal on purpose (it travels through shared UI state as JSON).
/// </summary>
public sealed class ReceiptProposal
{
    public string Vendor { get; set; } = "";
    public decimal Amount { get; set; }

    /// <summary>yyyy-MM-dd, or empty when the receipt had no readable date.</summary>
    public string Date { get; set; } = "";
    public string Category { get; set; } = "";
    public string Currency { get; set; } = "";

    /// <summary>Why the category differs from the model's first guess (vendor history), or empty.</summary>
    public string Note { get; set; } = "";
}

public sealed record ReceiptReadResult(ReceiptProposal? Proposal, string? Error);

public sealed record ReceiptCommitResult(Guid? TransactionId, string? Error);

/// <summary>
/// Reads one receipt of the given user and PROPOSES what to record. Unlike the extract_receipt script, it writes nothing:
/// no transaction, no change to the receipt. The receipt is looked up through a context bound to <paramref name="userId"/>,
/// so another user's receipt is "not found" exactly like a missing one.
/// </summary>
public static class ReceiptReader
{
    public static async Task<ReceiptReadResult> ReadAsync(
        IChatClient chatClient, IServiceScopeFactory scopeFactory, Guid userId, Guid receiptId, bool supportsVision,
        CancellationToken cancellationToken = default)
    {
        if (!supportsVision)
        {
            return new(null, "This AI provider doesn't support image input: ask the user to enter the receipt's vendor, amount and date by hand.");
        }

        using var scope = scopeFactory.CreateScope();
        await using var db = ReceiptOcrSkillFactory.CreateDbContext(scope.ServiceProvider, userId);

        var receipt = await db.Receipts.AsNoTracking().FirstOrDefaultAsync(r => r.Id == receiptId, cancellationToken);
        if (receipt is null)
        {
            return new(null, "Receipt not found.");
        }

        if (receipt.OcrStatus != ReceiptOcrStatus.Pending)
        {
            return new(null, $"This receipt was already processed (status: {receipt.OcrStatus}).");
        }

        string raw;
        try
        {
            var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User,
                [
                    new TextContent(ReceiptOcrSkillFactory.ExtractionPrompt),
                    new DataContent(receipt.ImageBytes, receipt.ContentType),
                ]),
            ], cancellationToken: cancellationToken);
            raw = response.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, "The AI provider call failed. The receipt was not changed: ask the user to try again or enter it by hand.");
        }

        var extracted = ReceiptOcrSkillFactory.TryParseExtraction(raw);
        if (extracted?.Amount is not { } amount || amount <= 0)
        {
            return new(null, "Couldn't read a usable amount from this receipt. The receipt was not changed.");
        }

        var (category, historyNote, currency, _) = await ReceiptOcrSkillFactory.ResolveAsync(db, userId, extracted);
        return new(new ReceiptProposal
        {
            Vendor = Clean(extracted.Vendor, ReceiptCommit.MaxVendorChars),
            Amount = amount,
            Date = extracted.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
            Category = category.Name,
            Currency = currency,
            Note = Clean(historyNote, 200),
        }, null);
    }

    internal static string Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var cleaned = new string(text.Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }
}

/// <summary>
/// Records a receipt as a transaction from values the USER reviewed. The caller passes a context already scoped to the user
/// (the page's own, or one bound to a fixed user), and every field is checked again here: it came from a form that
/// started as model output, so it is never trusted as-is.
/// </summary>
public static class ReceiptCommit
{
    public const int MaxVendorChars = 100;
    private const decimal MaxAmount = 1_000_000_000m;

    public static async Task<ReceiptCommitResult> CommitAsync(
        FinanceDbContext db, Guid userId, Guid receiptId, ReceiptProposal fields, CancellationToken cancellationToken = default)
    {
        if (fields.Amount <= 0 || fields.Amount > MaxAmount)
        {
            return new(null, "The amount must be greater than zero.");
        }

        var receipt = await db.Receipts.FirstOrDefaultAsync(r => r.Id == receiptId, cancellationToken);
        if (receipt is null)
        {
            return new(null, "Receipt not found.");
        }

        if (receipt.OcrStatus != ReceiptOcrStatus.Pending)
        {
            return new(null, $"This receipt was already processed (status: {receipt.OcrStatus}).");
        }

        var category = await ReceiptOcrSkillFactory.FindCategoryAsync(db, fields.Category)
            ?? await db.Categories.FirstAsync(c => c.Id == SeedData.OtherCategoryId, cancellationToken);

        var preferred = await ReceiptOcrSkillFactory.GetPreferredCurrencyAsync(db, userId);
        var code = fields.Currency?.Trim().ToUpperInvariant();
        var currency = code is not null && CurrencyFormatter.SupportedCurrencies.Contains(code) ? code : preferred;

        var date = DateOnly.TryParseExact(fields.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(DateTime.Now);
        var vendor = ReceiptReader.Clean(fields.Vendor, MaxVendorChars);

        var transaction = new Transaction
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CategoryId = category.Id,
            Amount = fields.Amount,
            Currency = currency,
            OccurredOn = date,
            Description = vendor.Length > 0 ? vendor : null,
            Source = TransactionSource.ReceiptOcr,
            ReceiptId = receipt.Id,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.Transactions.Add(transaction);

        receipt.ExtractedVendor = vendor.Length > 0 ? vendor : null;
        receipt.ExtractedAmount = fields.Amount;
        receipt.ExtractedDate = date;
        receipt.ExtractedCategoryId = category.Id;
        receipt.ExtractedCurrency = currency;
        receipt.OcrStatus = ReceiptOcrStatus.Succeeded;
        receipt.ResultingTransactionId = transaction.Id;

        await db.SaveChangesAsync(cancellationToken);
        return new(transaction.Id, null);
    }
}
