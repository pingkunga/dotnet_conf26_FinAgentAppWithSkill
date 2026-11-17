using FinanceApp.Core;
using FinanceApp.Core.Entities;

namespace FinanceApp.Skills.ReceiptOcr;

public sealed record ReceiptUploadResult(Guid? ReceiptId, string? Error);

/// <summary>
/// Stores an uploaded receipt image for ONE user, waiting to be read. The browser's content type is not trusted: the type is decided
/// from the file's own first bytes, and anything that is not a recognised image is refused (the bytes are later sent to a model).
/// </summary>
public static class ReceiptUploads
{
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>The image type the bytes really are, or null when they are not an image we accept.</summary>
    public static string? SniffImageType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 8 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return "image/png";
        }

        if (bytes.Length >= 6 && bytes[..4].SequenceEqual("GIF8"u8))
        {
            return "image/gif";
        }

        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        return null;
    }

    /// <param name="db">A context already bound to <paramref name="userId"/> (the page's own).</param>
    public static async Task<ReceiptUploadResult> CreateAsync(
        FinanceDbContext db, Guid userId, byte[] bytes, CancellationToken cancellationToken = default)
    {
        if (bytes.Length == 0)
        {
            return new(null, "The file is empty.");
        }

        if (bytes.Length > MaxBytes)
        {
            return new(null, $"File too large: the limit is {MaxBytes / 1024 / 1024} MB.");
        }

        if (SniffImageType(bytes) is not { } type)
        {
            return new(null, "That file is not a JPEG, PNG, WebP or GIF image.");
        }

        var receipt = new Receipt
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ImageBytes = bytes,
            ContentType = type,
            UploadedAtUtc = DateTime.UtcNow,
            OcrStatus = ReceiptOcrStatus.Pending,
        };
        db.Receipts.Add(receipt);
        await db.SaveChangesAsync(cancellationToken);
        return new(receipt.Id, null);
    }
}
