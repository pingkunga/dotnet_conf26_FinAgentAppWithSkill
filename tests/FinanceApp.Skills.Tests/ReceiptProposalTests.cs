using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using FinanceApp.Core.Entities;
using FinanceApp.Skills.ReceiptOcr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceApp.Skills.Tests;

/// <summary>
/// The "propose, let the user review, then record" split of receipt OCR (used by /agui-chat-advance): <see cref="ReceiptReader"/> only
/// reads and proposes (it writes nothing), <see cref="ReceiptCommit"/> records what the USER confirmed. Both are scoped to one user.
/// </summary>
public sealed class ReceiptProposalTests
{
    private const string Json = """{"vendor":"Starbucks","amount":4.5,"date":"2026-08-01","category":"Dining","currency":"usd"}""";

    [Fact]
    public async Task Read_ProposesTheFields_AndWritesNothing()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);

        var result = await ReceiptReader.ReadAsync(new FakeChat(Json), BuildScopeFactory(dbName), userId, receipt.Id, supportsVision: true);

        Assert.Null(result.Error);
        var p = result.Proposal!;
        Assert.Equal("Starbucks", p.Vendor);
        Assert.Equal(4.5m, p.Amount);
        Assert.Equal("2026-08-01", p.Date);
        Assert.Equal("Dining", p.Category);
        Assert.Equal("USD", p.Currency);

        await using var db = await OpenDbAsync(dbName, userId);
        Assert.Empty(await db.Transactions.ToListAsync());
        var saved = await db.Receipts.FirstAsync(r => r.Id == receipt.Id);
        Assert.Equal(ReceiptOcrStatus.Pending, saved.OcrStatus);     // still waiting for the user
        Assert.Null(saved.ResultingTransactionId);
    }

    [Fact]
    public async Task Read_AnotherUsersReceipt_IsNotFound_AndTheModelIsNeverCalled()
    {
        var dbName = Guid.NewGuid().ToString();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, owner);

        var result = await ReceiptReader.ReadAsync(new ThrowingChat(), BuildScopeFactory(dbName), other, receipt.Id, supportsVision: true);

        Assert.Null(result.Proposal);
        Assert.Equal("Receipt not found.", result.Error);
    }

    [Fact]
    public async Task Read_WhenVisionIsUnsupported_ReturnsAnErrorWithoutTouchingTheModelOrTheDatabase()
    {
        var result = await ReceiptReader.ReadAsync(null!, null!, Guid.NewGuid(), Guid.NewGuid(), supportsVision: false);

        Assert.Null(result.Proposal);
        Assert.Contains("image input", result.Error);
    }

    [Fact]
    public async Task Read_WithNoUsableAmount_ReturnsAnError_AndLeavesTheReceiptAlone()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);

        var result = await ReceiptReader.ReadAsync(
            new FakeChat("""{"vendor":"Blurry","amount":0,"date":null}"""), BuildScopeFactory(dbName), userId, receipt.Id, true);

        Assert.Null(result.Proposal);
        Assert.Contains("usable amount", result.Error);
        await using var db = await OpenDbAsync(dbName, userId);
        Assert.Equal(ReceiptOcrStatus.Pending, (await db.Receipts.FirstAsync(r => r.Id == receipt.Id)).OcrStatus);
    }

    [Fact]
    public async Task Read_WhenTheProviderFails_ReturnsAGenericError_NotTheExceptionText()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);

        var result = await ReceiptReader.ReadAsync(new ThrowingChat(), BuildScopeFactory(dbName), userId, receipt.Id, true);

        Assert.Null(result.Proposal);
        Assert.DoesNotContain("simulated", result.Error);
        Assert.Contains("failed", result.Error);
    }

    [Fact]
    public async Task Read_AReceiptAlreadyProcessed_IsRefused()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);
        await ReceiptCommit.CommitAsync(await OpenDbAsync(dbName, userId), userId, receipt.Id, new ReceiptProposal { Vendor = "x", Amount = 1, Category = "Dining" });

        var result = await ReceiptReader.ReadAsync(new FakeChat(Json), BuildScopeFactory(dbName), userId, receipt.Id, true);

        Assert.Null(result.Proposal);
        Assert.Contains("already processed", result.Error);
    }

    [Fact]
    public async Task Commit_RecordsTheValuesTheUserEdited_AndMarksTheReceiptSucceeded()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);
        await using var db = await OpenDbAsync(dbName, userId);

        var result = await ReceiptCommit.CommitAsync(db, userId, receipt.Id,
            new ReceiptProposal { Vendor = "  Corner Cafe ", Amount = 99.5m, Date = "2026-08-02", Category = "Dining", Currency = "thb" });

        Assert.Null(result.Error);
        var tx = await db.Transactions.SingleAsync();
        Assert.Equal(result.TransactionId, tx.Id);
        Assert.Equal(userId, tx.UserId);
        Assert.Equal(99.5m, tx.Amount);
        Assert.Equal("THB", tx.Currency);
        Assert.Equal(new DateOnly(2026, 8, 2), tx.OccurredOn);
        Assert.Equal("Corner Cafe", tx.Description);
        Assert.Equal(TransactionSource.ReceiptOcr, tx.Source);
        Assert.Equal(receipt.Id, tx.ReceiptId);
        var saved = await db.Receipts.SingleAsync();
        Assert.Equal(ReceiptOcrStatus.Succeeded, saved.OcrStatus);
        Assert.Equal(tx.Id, saved.ResultingTransactionId);
        Assert.Equal(99.5m, saved.ExtractedAmount);
    }

    [Fact]
    public async Task Commit_Twice_RecordsOnlyOneTransaction()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);
        await using var db = await OpenDbAsync(dbName, userId);
        var fields = new ReceiptProposal { Vendor = "x", Amount = 10, Category = "Dining" };

        var first = await ReceiptCommit.CommitAsync(db, userId, receipt.Id, fields);
        var second = await ReceiptCommit.CommitAsync(db, userId, receipt.Id, fields);

        Assert.Null(first.Error);
        Assert.Contains("already processed", second.Error);
        Assert.Single(await db.Transactions.ToListAsync());
    }

    [Fact]
    public async Task Commit_ForAnotherUsersReceipt_IsNotFound_AndWritesNothing()
    {
        var dbName = Guid.NewGuid().ToString();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, owner);
        await using var otherDb = await OpenDbAsync(dbName, other);

        var result = await ReceiptCommit.CommitAsync(otherDb, other, receipt.Id, new ReceiptProposal { Vendor = "x", Amount = 10, Category = "Dining" });

        Assert.Equal("Receipt not found.", result.Error);
        await using var ownerDb = await OpenDbAsync(dbName, owner);
        Assert.Empty(await ownerDb.Transactions.ToListAsync());
        Assert.Equal(ReceiptOcrStatus.Pending, (await ownerDb.Receipts.SingleAsync()).OcrStatus);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(2_000_000_000)]
    public async Task Commit_RefusesAnAmountOutOfRange(double amount)
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);
        await using var db = await OpenDbAsync(dbName, userId);

        var result = await ReceiptCommit.CommitAsync(db, userId, receipt.Id, new ReceiptProposal { Vendor = "x", Amount = (decimal)amount, Category = "Dining" });

        Assert.NotNull(result.Error);
        Assert.Empty(await db.Transactions.ToListAsync());
    }

    [Fact]
    public async Task Commit_FallsBackSafely_OnAnUnknownCategory_AGarbageCurrencyAndABadDate_AndCleansTheVendor()
    {
        var dbName = Guid.NewGuid().ToString();
        var userId = Guid.NewGuid();
        var receipt = await SeedPendingReceiptAsync(dbName, userId);
        await using var db = await OpenDbAsync(dbName, userId);

        var result = await ReceiptCommit.CommitAsync(db, userId, receipt.Id,
            new ReceiptProposal { Vendor = "A\u0000B\n" + new string('x', 300), Amount = 5, Date = "31/02/2026", Category = "NotACategory", Currency = "XYZ" });

        Assert.Null(result.Error);
        var tx = await db.Transactions.SingleAsync();
        Assert.Equal(SeedData.OtherCategoryId, tx.CategoryId);
        Assert.Equal("USD", tx.Currency);                                  // the preferred currency, not the garbage code
        Assert.Equal(DateOnly.FromDateTime(DateTime.Now), tx.OccurredOn);   // an unreadable date means today
        Assert.StartsWith("AB", tx.Description);
        Assert.Equal(ReceiptCommit.MaxVendorChars, tx.Description!.Length);
    }

    private static IServiceScopeFactory BuildScopeFactory(string dbName)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase(dbName).Options);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static async Task<FinanceDbContext> OpenDbAsync(string dbName, Guid? userId)
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase(dbName).Options;
        var db = new FinanceDbContext(options, new FixedCurrentUserAccessor(userId));
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static async Task<Receipt> SeedPendingReceiptAsync(string dbName, Guid userId)
    {
        await using var db = await OpenDbAsync(dbName, userId);
        var receipt = new Receipt
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ImageBytes = [1, 2, 3],
            ContentType = "image/jpeg",
            UploadedAtUtc = DateTime.UtcNow,
            OcrStatus = ReceiptOcrStatus.Pending,
        };
        db.Receipts.Add(receipt);
        await db.SaveChangesAsync();
        return receipt;
    }

    private sealed class FakeChat(string json) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ThrowingChat : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("simulated provider failure");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
