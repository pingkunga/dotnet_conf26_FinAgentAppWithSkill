using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// The symmetric key that signs and validates the short-lived bearer tokens for the <c>/agui</c> endpoints.
/// One singleton is shared by <see cref="AgUiAccessTokenIssuer"/> (signing) and the "AgUi" JwtBearer
/// scheme (validation), so both always agree.
/// </summary>
/// <remarks>
/// Source of the key, in order:
/// 1. <c>AgUi:SigningKey</c> configuration (env var <c>AgUi__SigningKey</c> or user-secrets) — required
///    outside Development. Deliberately NOT placed in appsettings.json.
/// 2. Development only: a random per-process key, so the app works out of the box. Tokens do not survive a
///    restart, and the key is never logged or written anywhere.
/// 3. Otherwise there is no key: the app still starts and every other page works, <c>/agui</c> rejects every
///    token (fail closed, 401) and <see cref="AgUiAccessTokenIssuer"/> throws.
/// </remarks>
public sealed class AgUiSigningKey
{
    /// <summary>Minimum length for a configured key (HS256 wants at least 256 bits).</summary>
    public const int MinimumConfiguredLength = 32;

    public AgUiSigningKey(IConfiguration configuration, IHostEnvironment environment, ILogger<AgUiSigningKey> logger)
    {
        var configured = configuration["AgUi:SigningKey"];
        if (!string.IsNullOrEmpty(configured))
        {
            if (configured.Length < MinimumConfiguredLength)
            {
                logger.LogWarning(
                    "AgUi:SigningKey is shorter than {Min} characters; AG-UI endpoints will reject every token until it is fixed.",
                    MinimumConfiguredLength);
                return;
            }

            Key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configured));
        }
        else if (environment.IsDevelopment())
        {
            Key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
            logger.LogInformation("AgUi:SigningKey is not configured; using an ephemeral per-process key (Development only).");
        }
        else
        {
            logger.LogWarning("AgUi:SigningKey is not configured; AG-UI endpoints will reject every token.");
        }
    }

    /// <summary>The key, or null when none is available (fail closed).</summary>
    public SecurityKey? Key { get; }
}
