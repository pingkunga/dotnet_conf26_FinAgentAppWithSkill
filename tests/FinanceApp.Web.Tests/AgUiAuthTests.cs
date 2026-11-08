using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using FinanceApp.Web.Services.AgUi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Tests;

/// <summary>
/// Step S1 of the AG-UI migration (docs/AGUI_Migration_Progress.md): the /agui endpoints accept ONLY a valid,
/// unexpired bearer token minted for the AG-UI audience with the AG-UI key. These tests go through the real
/// JwtBearer + authorization pipeline of the real FinanceApp.Web <c>Program</c> (in-process TestServer, no DB
/// is touched by /agui/health), the same way <c>McpServerConcurrentIsolationTests</c> does for the MCP server.
/// </summary>
public sealed class AgUiAuthTests
{
    private const string AgUiKey = "agui-test-signing-key-agui-test-signing-key";
    private const string OtherKey = "some-other-test-signing-key-some-other-test";

    private static WebApplicationFactory<Program> CreateFactory(string? agUiKey = AgUiKey)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Not Development: Program.cs always migrates the database in Development.
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Finance", "Host=unused;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("AUTO_MIGRATE", "false");
            if (agUiKey is not null)
            {
                builder.UseSetting("AgUi:SigningKey", agUiKey);
            }
        });

    private static string Mint(
        string key = AgUiKey,
        string issuer = AgUiAccessTokenIssuer.Issuer,
        string audience = AgUiAccessTokenIssuer.Audience,
        DateTime? notBefore = null,
        DateTime? expires = null,
        bool sign = true,
        Guid? userId = null)
    {
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: [new Claim(ClaimTypes.NameIdentifier, (userId ?? Guid.NewGuid()).ToString())],
            notBefore: notBefore,
            expires: expires ?? DateTime.UtcNow.AddMinutes(5),
            signingCredentials: sign
                ? new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256)
                : null);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<HttpStatusCode> GetHealthAsync(WebApplicationFactory<Program> factory, string? bearer)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/agui/health");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task Health_WithoutToken_Returns401()
    {
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, bearer: null));
    }

    [Fact]
    public async Task Health_WithValidToken_Returns200()
    {
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.OK, await GetHealthAsync(factory, Mint()));
    }

    [Fact]
    public async Task Health_WithTokenFromTheRealIssuer_Returns200()
    {
        await using var factory = CreateFactory();
        var issuer = factory.Services.GetRequiredService<AgUiAccessTokenIssuer>();

        Assert.Equal(HttpStatusCode.OK, await GetHealthAsync(factory, issuer.IssueToken(Guid.NewGuid())));
    }

    [Fact]
    public async Task Health_WithExpiredToken_Returns401()
    {
        await using var factory = CreateFactory();
        var expired = Mint(notBefore: DateTime.UtcNow.AddMinutes(-20), expires: DateTime.UtcNow.AddMinutes(-10));

        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, expired));
    }

    [Fact]
    public async Task Health_WithTokenSignedByAnotherKey_Returns401()
    {
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, Mint(key: OtherKey)));
    }

    [Fact]
    public async Task Health_WithUnsignedToken_Returns401()
    {
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, Mint(sign: false)));
    }

    [Fact]
    public async Task Health_WithWrongAudience_Returns401()
    {
        // A token minted for the MCP server, even signed with the right key, must not work here.
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, Mint(audience: "FinanceApp.McpServer")));
    }

    [Fact]
    public async Task Health_WithWrongIssuer_Returns401()
    {
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, Mint(issuer: "someone-else")));
    }

    [Fact]
    public async Task Health_WithMalformedToken_Returns401()
    {
        await using var factory = CreateFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, "not-a-jwt"));
    }

    [Fact]
    public async Task NoKeyConfigured_AppStillStarts_AndRejectsEveryToken_FailClosed()
    {
        await using var factory = CreateFactory(agUiKey: null);

        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, bearer: null));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetHealthAsync(factory, Mint()));

        var issuer = factory.Services.GetRequiredService<AgUiAccessTokenIssuer>();
        Assert.Throws<InvalidOperationException>(() => issuer.IssueToken(Guid.NewGuid()));
    }

    [Fact]
    public async Task OtherPages_AreNotAffected_ByTheNewScheme()
    {
        // The Identity cookie scheme must stay the default: an anonymous request to the home page is not
        // turned into a bearer 401 by the AG-UI scheme.
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/Account/Login");

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- AgUiSigningKey: where the key comes from ----

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static AgUiSigningKey BuildKey(string environment, string? configured)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configured is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?> { ["AgUi:SigningKey"] = configured })
            .Build();
        return new AgUiSigningKey(configuration, new FakeEnvironment(environment), NullLogger<AgUiSigningKey>.Instance);
    }

    [Fact]
    public void SigningKey_Configured_IsUsed_InAnyEnvironment()
    {
        Assert.NotNull(BuildKey(Environments.Production, AgUiKey).Key);
        Assert.NotNull(BuildKey(Environments.Development, AgUiKey).Key);
    }

    [Fact]
    public void SigningKey_NotConfigured_Development_GetsAnEphemeralKey_ThatDiffersPerInstance()
    {
        var first = BuildKey(Environments.Development, configured: null);
        var second = BuildKey(Environments.Development, configured: null);

        Assert.NotNull(first.Key);
        Assert.NotNull(second.Key);
        Assert.NotEqual(
            Convert.ToBase64String(((SymmetricSecurityKey)first.Key!).Key),
            Convert.ToBase64String(((SymmetricSecurityKey)second.Key!).Key));
    }

    [Fact]
    public void SigningKey_NotConfigured_OutsideDevelopment_HasNoKey()
    {
        Assert.Null(BuildKey(Environments.Production, configured: null).Key);
        Assert.Null(BuildKey("Testing", configured: null).Key);
    }

    [Fact]
    public void SigningKey_TooShort_HasNoKey_EvenInDevelopment()
    {
        Assert.Null(BuildKey(Environments.Production, "short").Key);
        Assert.Null(BuildKey(Environments.Development, "short").Key);
    }
}
