using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using FinanceApp.Core.Entities;
using FinanceApp.Skills.ReceiptOcr;
using Microsoft.EntityFrameworkCore;

namespace FinanceApp.Skills.Tests;

public sealed class ReceiptUploadsTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0];
    private static readonly byte[] Webp = [.. "RIFF"u8, 1, 2, 3, 4, .. "WEBPVP8 "u8];
    private static readonly byte[] Gif = [.. "GIF89a"u8, 0, 0];

    [Fact]
    public void Sniff_RecognisesTheImageTypesByTheirOwnBytes()
    {
        Assert.Equal("image/jpeg", ReceiptUploads.SniffImageType(Jpeg));
        Assert.Equal("image/png", ReceiptUploads.SniffImageType(Png));
        Assert.Equal("image/webp", ReceiptUploads.SniffImageType(Webp));
        Assert.Equal("image/gif", ReceiptUploads.SniffImageType(Gif));
    }

    [Theory]
    [InlineData("hello, I am a text file")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>")]
    [InlineData("%PDF-1.7")]
    [InlineData("")]
    public void Sniff_RefusesAnythingThatIsNotAnAcceptedImage(string text)
        => Assert.Null(ReceiptUploads.SniffImageType(System.Text.Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task Create_StoresAPendingReceiptForThatUser_WithTheTypeTheBytesReallyAre()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        await using var db = await OpenDbAsync(dbName, userId);

        var result = await ReceiptUploads.CreateAsync(db, userId, Png);

        Assert.Null(result.Error);
        var saved = await db.Receipts.SingleAsync();
        Assert.Equal(result.ReceiptId, saved.Id);
        Assert.Equal(userId, saved.UserId);
        Assert.Equal("image/png", saved.ContentType);
        Assert.Equal(ReceiptOcrStatus.Pending, saved.OcrStatus);
        Assert.Equal(Png, saved.ImageBytes);
    }

    [Fact]
    public async Task Create_RefusesANonImage_AnEmptyFile_AndAnOversizedOne_AndStoresNothing()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        await using var db = await OpenDbAsync(dbName, userId);
        var tooBig = new byte[ReceiptUploads.MaxBytes + 1];
        Jpeg.CopyTo(tooBig, 0);

        var text = await ReceiptUploads.CreateAsync(db, userId, "not an image"u8.ToArray());
        var empty = await ReceiptUploads.CreateAsync(db, userId, []);
        var big = await ReceiptUploads.CreateAsync(db, userId, tooBig);

        Assert.Contains("not a JPEG", text.Error);
        Assert.Contains("empty", empty.Error);
        Assert.Contains("too large", big.Error);
        Assert.Empty(await db.Receipts.ToListAsync());
    }

    [Fact]
    public async Task Create_ForOneUser_IsInvisibleToAnother()
    {
        var dbName = Guid.NewGuid().ToString();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using (var dbA = await OpenDbAsync(dbName, a)) { await ReceiptUploads.CreateAsync(dbA, a, Jpeg); }

        await using var dbB = await OpenDbAsync(dbName, b);

        Assert.Empty(await dbB.Receipts.ToListAsync());
    }

    private static async Task<FinanceDbContext> OpenDbAsync(string dbName, Guid? userId)
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase(dbName).Options;
        var db = new FinanceDbContext(options, new FixedCurrentUserAccessor(userId));
        await db.Database.EnsureCreatedAsync();
        return db;
    }
}
