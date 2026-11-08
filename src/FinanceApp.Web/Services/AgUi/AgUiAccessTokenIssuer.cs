using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Issues short-lived JWT access tokens for the AG-UI endpoints.
/// </summary>
/// <param name="signingKey"></param>
public sealed class AgUiAccessTokenIssuer(AgUiSigningKey signingKey)
{
    public const string Scheme = "AgUi";
    public const string Policy = "AgUi";
    public const string Issuer = "FinanceApp.Web";
    public const string Audience = "FinanceApp.AgUi";

    /// <summary>
    /// Short on purpose: a circuit mints a fresh token per request (later steps), so there is no reason for a
    /// leaked token to stay useful.
    /// </summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(5);

    public string IssueToken(Guid userId)
    {
        var key = signingKey.Key
            ?? throw new InvalidOperationException(
                "AgUi:SigningKey is not configured (set the AgUi__SigningKey environment variable, at least 32 characters).");

        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            expires: DateTime.UtcNow.Add(TokenLifetime),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
