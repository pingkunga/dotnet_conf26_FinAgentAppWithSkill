using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Services.AgUi;

public static class AgUiServiceCollectionExtensions
{
    /// <summary>
    /// Registers the "AgUi" JwtBearer scheme and authorization policy for the /agui endpoints.
    /// </summary>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IServiceCollection AddAgUiAuth(this IServiceCollection services)
    {
        services.AddSingleton<AgUiSigningKey>();
        services.AddSingleton<AgUiAccessTokenIssuer>();

        // Per-request identity for /agui, and the per-circuit client that calls it (Step S2).
        services.AddHttpContextAccessor();
        services.AddScoped<AgentRequestContext>();
        services.AddScoped<AgUiHttpClientFactory>();

        // AG-UI server plumbing + the /agui/draft pilot agent (Step S3). The agent is built lazily on first request.
        services.AddAGUIServer();
        services.AddSingleton<Draft.DraftAgentProvider>();
        services.AddSingleton<Chat.ChatAgentProvider>();

        // AddAuthentication() with no arguments only returns the builder — it does not change the defaults
        // (cookie scheme) set in Program.cs.
        services.AddAuthentication()
            .AddJwtBearer(AgUiAccessTokenIssuer.Scheme, _ => { });

        // The key is resolved from DI when the scheme's options are first built (not at registration), so the
        // app starts even when no key is configured; in that case IssuerSigningKey stays null and every token
        // fails validation (fail closed).
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureAgUiJwtBearer>();

        services.AddAuthorizationBuilder()
            .AddPolicy(AgUiAccessTokenIssuer.Policy, policy => policy
                .AddAuthenticationSchemes(AgUiAccessTokenIssuer.Scheme)
                .RequireAuthenticatedUser());

        return services;
    }

    private sealed class ConfigureAgUiJwtBearer(AgUiSigningKey signingKey) : IConfigureNamedOptions<JwtBearerOptions>
    {
        public void Configure(JwtBearerOptions options) { }

        public void Configure(string? name, JwtBearerOptions options)
        {
            if (name != AgUiAccessTokenIssuer.Scheme)
            {
                return;
            }

            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = AgUiAccessTokenIssuer.Issuer,
                ValidateAudience = true,
                ValidAudience = AgUiAccessTokenIssuer.Audience,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                IssuerSigningKey = signingKey.Key,
            };
        }
    }
}
