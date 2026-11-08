using System.Net.Http.Headers;
using FinanceApp.Core.Abstractions;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Creates the <see cref="HttpClient"/> a Blazor circuit uses to call this app's own <c>/agui</c> endpoints.
/// Scoped (one per circuit) on purpose: it must see the circuit's <see cref="ICurrentUserAccessor"/>. The
/// obvious alternative, <c>AddHttpClient().AddHttpMessageHandler&lt;T&gt;()</c>, builds handlers in a separate DI
/// scope that cannot see the circuit's authenticated user.
/// </summary>
/// <param name="currentUser"></param>
/// <param name="tokenIssuer"></param>
/// <param name="configuration"></param>
public sealed class AgUiHttpClientFactory(
    ICurrentUserAccessor currentUser,
    AgUiAccessTokenIssuer tokenIssuer,
    IConfiguration configuration)
{
    // One shared connection pool for every circuit. AllowAutoRedirect is off so a redirect (for example
    // HTTP -> HTTPS) shows up as an explicit 3xx instead of silently dropping the Authorization header.
    private static readonly HttpMessageHandler SharedInner = new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    /// <summary>
    /// Base address for self-calls: <c>AgUi:BaseUrl</c> if configured, otherwise the address the browser used.
    /// </summary>
    public Uri ResolveBaseAddress(string browserBaseUri)
        => new(configuration["AgUi:BaseUrl"] is { Length: > 0 } configured ? configured : browserBaseUri);

    /// <summary>
    /// A client that mints a fresh 5-minute token for the circuit's user on every request.
    /// <paramref name="inner"/> is for tests; production uses the shared pool.
    /// </summary>
    public HttpClient CreateClient(Uri baseAddress, HttpMessageHandler? inner = null)
    {
        var handler = new AgUiBearerHandler(tokenIssuer, currentUser) { InnerHandler = inner ?? SharedInner };
        return new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = baseAddress,
            // Streaming AG-UI responses stay open for a whole agent run; callers pass a CancellationToken.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>A client with no credentials at all (used by diagnostics to prove /agui refuses anonymous calls).</summary>
    public HttpClient CreateAnonymousClient(Uri baseAddress, HttpMessageHandler? inner = null)
        => new(inner ?? SharedInner, disposeHandler: false) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>The token this circuit's user would send (used by diagnostics to build a tampered copy).</summary>
    public string IssueTokenForCurrentUser() => tokenIssuer.IssueToken(RequireUserId(currentUser));

    internal static Guid RequireUserId(ICurrentUserAccessor currentUser)
        => currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in this circuit; refusing to call /agui.");
}

/// <summary>
/// Attaches a bearer token to every outgoing request. The identity in the token comes from the circuit's
/// authenticated user, never from anything the model or the browser supplies.
/// </summary>
internal sealed class AgUiBearerHandler(AgUiAccessTokenIssuer tokenIssuer, ICurrentUserAccessor currentUser) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var userId = AgUiHttpClientFactory.RequireUserId(currentUser);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenIssuer.IssueToken(userId));
        return base.SendAsync(request, cancellationToken);
    }
}
