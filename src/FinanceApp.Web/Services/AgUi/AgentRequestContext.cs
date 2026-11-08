using System.Security.Claims;
using FinanceApp.Core.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>The authenticated user of one AG-UI request, with the preferences that change agent behaviour.</summary>
public sealed record AgentUser(Guid UserId, bool AutoApproveWrites, bool AutoApproveExecuteScript, string PreferredCurrency);

/// <summary>
/// Who is making this AG-UI request, resolved per request (scoped) and only from the bearer token that the
/// "AgUi" scheme itself validated (docs/spec.md §2a point 7).
/// </summary>
/// <remarks>
/// Identity is never read from a request body, header, query string, AG-UI state or tool argument. The token is
/// re-authenticated with the "AgUi" scheme explicitly (the handler caches the result per request), instead of
/// trusting <c>HttpContext.User</c>, which could also hold a cookie principal if an endpoint were mapped without
/// the AG-UI policy. Anything that is not a valid AG-UI token for an existing user yields <c>null</c>: callers
/// must treat that as "no user" and refuse (fail closed).
/// The user row is loaded once per request and cached, so approval toggles etc. always reflect the database at
/// the time of the request (not at the time an agent happened to be built).
/// </remarks>
public sealed class AgentRequestContext(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
{
    private Task<AgentUser?>? _user;

    public Task<AgentUser?> GetUserAsync() => _user ??= LoadAsync();

    private async Task<AgentUser?> LoadAsync()
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return null; // not inside an HTTP request (e.g. a Blazor circuit): no AG-UI identity
        }

        var result = await httpContext.AuthenticateAsync(AgUiAccessTokenIssuer.Scheme);
        if (!result.Succeeded || result.Principal is null)
        {
            return null;
        }

        var claim = result.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(claim, out var userId) || userId == Guid.Empty)
        {
            return null;
        }

        var user = await userManager.FindByIdAsync(userId.ToString());
        return user is null
            ? null
            : new AgentUser(user.Id, user.AutoApproveWrites, user.AutoApproveExecuteScript, user.PreferredCurrency);
    }
}
