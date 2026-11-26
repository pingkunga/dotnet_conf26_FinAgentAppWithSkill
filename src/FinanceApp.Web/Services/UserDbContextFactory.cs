using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace FinanceApp.Web.Services;

/// <summary>
/// Gives a page or component its own short-lived <see cref="FinanceDbContext"/> for ONE operation, bound to the signed-in user.
/// A Blazor circuit has one scoped context shared by every component, and an EF Core context cannot run two operations at once,
/// so a page and a child component that both awaited a query on it could throw "A second operation was started on this context
/// instance". Create one per operation and dispose it: <c>await using var db = Factory.Create();</c>.
/// Same pattern as <c>BudgetSkill.CreateDbContext</c>. No user means no context (fail closed), never an unfiltered one.
/// </summary>
public sealed class UserDbContextFactory(DbContextOptions<FinanceDbContext> options, ICurrentUserAccessor currentUser)
{
    /// <summary>The signed-in user, from the circuit only (never from the model or the browser).</summary>
    public Guid UserId => currentUser.UserId ?? throw new InvalidOperationException("There is no signed-in user.");

    public FinanceDbContext Create()
    {
        var userId = currentUser.UserId ?? throw new InvalidOperationException("There is no signed-in user.");
        return new FinanceDbContext(options, new FixedCurrentUserAccessor(userId));
    }
}
