using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using FinanceApp.Core.Entities;
using FinanceApp.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace FinanceApp.Web.Tests;

/// <summary>
/// The factory gives each operation its own context bound to the signed-in user. The InMemory provider does not throw the
/// "second operation" error, so these tests prove what the fix relies on (separate instances, user filter, fail closed), not the race.
/// </summary>
public class UserDbContextFactoryTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private static DbContextOptions<FinanceDbContext> Options(string name)
        => new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase(name).Options;

    private sealed class Accessor(Guid? userId) : ICurrentUserAccessor
    {
        public Guid? UserId { get; } = userId;
    }

    private static async Task SeedAsync(DbContextOptions<FinanceDbContext> options)
    {
        foreach (var (user, amount) in new[] { (UserA, 10m), (UserB, 99m) })
        {
            await using var db = new FinanceDbContext(options, new FixedCurrentUserAccessor(user));
            db.Transactions.Add(new Transaction
            {
                Id = Guid.NewGuid(),
                UserId = user,
                Amount = amount,
                Currency = "USD",
                OccurredOn = new DateOnly(2026, 11, 1),
                Source = TransactionSource.Manual,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Create_SeesOnlyTheSignedInUsersRows()
    {
        var options = Options(nameof(Create_SeesOnlyTheSignedInUsersRows));
        await SeedAsync(options);

        await using var db = new UserDbContextFactory(options, new Accessor(UserA)).Create();
        var rows = await db.Transactions.ToListAsync();

        var row = Assert.Single(rows);
        Assert.Equal(10m, row.Amount);
    }

    [Fact]
    public void Create_ReturnsANewContextEachTime()
    {
        var factory = new UserDbContextFactory(Options(nameof(Create_ReturnsANewContextEachTime)), new Accessor(UserA));

        using var first = factory.Create();
        using var second = factory.Create();

        Assert.NotSame(first, second);
    }

    [Fact]
    public void Create_WithoutAUser_Throws()
    {
        var factory = new UserDbContextFactory(Options(nameof(Create_WithoutAUser_Throws)), new Accessor(null));

        Assert.Throws<InvalidOperationException>(() => factory.Create());
    }

    [Fact]
    public async Task TwoContextsFromTheFactory_CanQueryAtTheSameTime()
    {
        var options = Options(nameof(TwoContextsFromTheFactory_CanQueryAtTheSameTime));
        await SeedAsync(options);
        var factory = new UserDbContextFactory(options, new Accessor(UserB));

        async Task<int> Count()
        {
            await using var db = factory.Create();
            return await db.Transactions.CountAsync();
        }

        var counts = await Task.WhenAll(Count(), Count(), Count());

        Assert.All(counts, c => Assert.Equal(1, c));
    }
}
