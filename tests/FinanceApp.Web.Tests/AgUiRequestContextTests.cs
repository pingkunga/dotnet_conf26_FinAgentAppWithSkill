using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FinanceApp.Core;
using FinanceApp.Core.Abstractions;
using FinanceApp.Core.Entities;
using FinanceApp.Web.Services.AgUi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Tests;

/// <summary>
/// Step S2 of the AG-UI migration (docs/AGUI_Migration_Progress.md): the server resolves "who is calling" for
/// an /agui request only from the bearer token its own scheme validated, per request, and the circuit-side
/// client attaches a token for the circuit's signed-in user. Real JwtBearer pipeline, real UserManager over an
/// EF Core InMemory database (no Postgres), as in <c>AgUiAuthTests</c>.
/// </summary>
public sealed class AgUiRequestContextTests
{
    private const string AgUiKey = "agui-test-signing-key-agui-test-signing-key";

    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid UserB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    private static WebApplicationFactory<Program> CreateFactory(bool diagnostics = true)
    {
        var dbName = Guid.NewGuid().ToString();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Finance", "Host=unused;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("AUTO_MIGRATE", "false");
            builder.UseSetting("AgUi:SigningKey", AgUiKey);
            builder.UseSetting("AgUi:EnableDiagnostics", diagnostics ? "true" : "false");
            builder.ConfigureTestServices(services =>
            {
                // Replace the Npgsql registration (options + EF's per-provider configuration) with InMemory.
                var stale = services.Where(d =>
                    d.ServiceType.IsGenericType
                    && d.ServiceType.GenericTypeArguments.Contains(typeof(FinanceDbContext))
                    && (d.ServiceType.Name.StartsWith("DbContextOptions", StringComparison.Ordinal)
                        || d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal)))
                    .ToList();
                foreach (var descriptor in stale)
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<FinanceDbContext>(o => o.UseInMemoryDatabase(dbName));
            });
        });
    }

    private static async Task SeedUsersAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new ApplicationUser
        {
            Id = UserA, UserName = "a@test", NormalizedUserName = "A@TEST", Email = "a@test",
            AutoApproveWrites = false, AutoApproveExecuteScript = true, PreferredCurrency = "THB",
        });
        db.Users.Add(new ApplicationUser
        {
            Id = UserB, UserName = "b@test", NormalizedUserName = "B@TEST", Email = "b@test",
            AutoApproveWrites = true, AutoApproveExecuteScript = false, PreferredCurrency = "USD",
        });
        await db.SaveChangesAsync();
    }

    private static string Mint(Guid userId) => Mint([new Claim(ClaimTypes.NameIdentifier, userId.ToString())]);

    private static string Mint(IEnumerable<Claim> claims)
    {
        var token = new JwtSecurityToken(
            issuer: AgUiAccessTokenIssuer.Issuer,
            audience: AgUiAccessTokenIssuer.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AgUiKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<(HttpStatusCode Status, JsonElement? Body)> WhoAmIAsync(
        WebApplicationFactory<Program> factory, string? bearer, string path = "/agui/whoami", Dictionary<string, string>? headers = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        foreach (var (key, value) in headers ?? [])
        {
            request.Headers.TryAddWithoutValidation(key, value);
        }

        using var response = await client.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null);
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.Clone());
    }

    [Fact]
    public async Task WhoAmI_WithoutToken_Returns401()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        Assert.Equal(HttpStatusCode.Unauthorized, (await WhoAmIAsync(factory, bearer: null)).Status);
    }

    [Fact]
    public async Task WhoAmI_ReturnsTheTokensUser_AndThatUsersStoredPreferences()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        var a = await WhoAmIAsync(factory, Mint(UserA));
        var b = await WhoAmIAsync(factory, Mint(UserB));

        Assert.Equal(HttpStatusCode.OK, a.Status);
        Assert.Equal(UserA, a.Body!.Value.GetProperty("userId").GetGuid());
        Assert.False(a.Body.Value.GetProperty("autoApproveWrites").GetBoolean());
        Assert.True(a.Body.Value.GetProperty("autoApproveExecuteScript").GetBoolean());
        Assert.Equal("THB", a.Body.Value.GetProperty("preferredCurrency").GetString());

        Assert.Equal(UserB, b.Body!.Value.GetProperty("userId").GetGuid());
        Assert.True(b.Body.Value.GetProperty("autoApproveWrites").GetBoolean());
        Assert.False(b.Body.Value.GetProperty("autoApproveExecuteScript").GetBoolean());
        Assert.Equal("USD", b.Body.Value.GetProperty("preferredCurrency").GetString());
    }

    [Fact]
    public async Task WhoAmI_ManyConcurrentRequestsFromTwoUsers_NeverMixIdentities()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);
        var tokenA = Mint(UserA);
        var tokenB = Mint(UserB);

        var calls = Enumerable.Range(0, 40).Select(async i =>
        {
            var (expected, token) = i % 2 == 0 ? (UserA, tokenA) : (UserB, tokenB);
            var result = await WhoAmIAsync(factory, token);
            return (expected, status: result.Status, actual: result.Body?.GetProperty("userId").GetGuid());
        });

        foreach (var (expected, status, actual) in await Task.WhenAll(calls))
        {
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task WhoAmI_IgnoresAUserIdSuppliedInQueryOrHeaders()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        var result = await WhoAmIAsync(
            factory,
            Mint(UserA),
            path: $"/agui/whoami?userId={UserB}&sub={UserB}",
            headers: new() { ["X-User-Id"] = UserB.ToString(), ["X-UserId"] = UserB.ToString() });

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(UserA, result.Body!.Value.GetProperty("userId").GetGuid());
    }

    [Fact]
    public async Task WhoAmI_ValidTokenForAUserThatDoesNotExist_Returns401()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        Assert.Equal(HttpStatusCode.Unauthorized, (await WhoAmIAsync(factory, Mint(Guid.NewGuid()))).Status);
    }

    [Fact]
    public async Task WhoAmI_ValidTokenWithoutAUserIdClaim_Returns401()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        Assert.Equal(HttpStatusCode.Unauthorized, (await WhoAmIAsync(factory, Mint([new Claim("foo", "bar")]))).Status);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task WhoAmI_ValidTokenWithAnInvalidUserId_Returns401(string subject)
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        var token = Mint([new Claim(ClaimTypes.NameIdentifier, subject)]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await WhoAmIAsync(factory, token)).Status);
    }

    [Fact]
    public async Task WhoAmI_SeesPreferenceChangesOnTheNextRequest_NotFrozenAtSomeEarlierTime()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        var before = await WhoAmIAsync(factory, Mint(UserA));
        Assert.False(before.Body!.Value.GetProperty("autoApproveWrites").GetBoolean());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
            (await db.Users.FirstAsync(u => u.Id == UserA)).AutoApproveWrites = true;
            await db.SaveChangesAsync();
        }

        var after = await WhoAmIAsync(factory, Mint(UserA));
        Assert.True(after.Body!.Value.GetProperty("autoApproveWrites").GetBoolean());
    }

    [Fact]
    public async Task WhoAmI_IsNotMapped_WhenDiagnosticsAreDisabled()
    {
        await using var factory = CreateFactory(diagnostics: false);
        await SeedUsersAsync(factory);

        Assert.Equal(HttpStatusCode.NotFound, (await WhoAmIAsync(factory, Mint(UserA))).Status);

        // health is not part of diagnostics and keeps working
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/agui/health");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Mint(UserA));
        using var health = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task RequestContext_DoesNotTrustAnAuthenticatedHttpContextUser_WithoutTheAgUiToken()
    {
        // If an endpoint were ever mapped without the AG-UI policy, HttpContext.User could hold the Identity
        // cookie principal. The context must still refuse to treat that as an AG-UI identity.
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        using var scope = factory.Services.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, UserA.ToString())], authenticationType: "Identity.Application")),
        };

        Assert.Null(await scope.ServiceProvider.GetRequiredService<AgentRequestContext>().GetUserAsync());
    }

    [Fact]
    public async Task RequestContext_OutsideAnHttpRequest_HasNoUser()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = null;

        Assert.Null(await scope.ServiceProvider.GetRequiredService<AgentRequestContext>().GetUserAsync());
    }

    // ---- circuit side: AgUiHttpClientFactory / bearer handler ----

    private static AgUiHttpClientFactory BuildClientFactory(WebApplicationFactory<Program> factory, Guid? circuitUser)
        => new(
            new FixedCurrentUserAccessor(circuitUser),
            factory.Services.GetRequiredService<AgUiAccessTokenIssuer>(),
            factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task CircuitClient_SendsATokenForTheCircuitsOwnUser(string who)
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);
        var circuitUser = who == "a" ? UserA : UserB;

        using var client = BuildClientFactory(factory, circuitUser)
            .CreateClient(new Uri("http://localhost/"), inner: factory.Server.CreateHandler());
        using var response = await client.GetAsync("agui/whoami");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(circuitUser, doc.RootElement.GetProperty("userId").GetGuid());
    }

    [Fact]
    public async Task CircuitClient_WithNoSignedInUser_RefusesToCall()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        using var client = BuildClientFactory(factory, circuitUser: null)
            .CreateClient(new Uri("http://localhost/"), inner: factory.Server.CreateHandler());

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("agui/whoami"));
    }

    [Fact]
    public async Task AnonymousClient_IsRejected()
    {
        await using var factory = CreateFactory();
        await SeedUsersAsync(factory);

        using var client = BuildClientFactory(factory, UserA)
            .CreateAnonymousClient(new Uri("http://localhost/"), inner: factory.Server.CreateHandler());
        using var response = await client.GetAsync("agui/whoami");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void ResolveBaseAddress_PrefersConfiguration_ThenTheBrowsersAddress()
    {
        var withConfig = new AgUiHttpClientFactory(
            new FixedCurrentUserAccessor(UserA),
            new AgUiAccessTokenIssuer(new AgUiSigningKey(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Development" },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AgUiSigningKey>.Instance)),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["AgUi:BaseUrl"] = "http://localhost:5000" }).Build());
        var without = new AgUiHttpClientFactory(
            new FixedCurrentUserAccessor(UserA),
            new AgUiAccessTokenIssuer(new AgUiSigningKey(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Development" },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AgUiSigningKey>.Instance)),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        Assert.Equal("http://localhost:5000/", withConfig.ResolveBaseAddress("https://localhost:7177/").ToString());
        Assert.Equal("https://localhost:7177/", without.ResolveBaseAddress("https://localhost:7177/").ToString());
    }
}
