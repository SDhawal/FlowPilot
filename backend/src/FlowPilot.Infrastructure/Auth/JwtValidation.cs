using Microsoft.IdentityModel.Tokens;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// How an access token is validated (docs/features/auth.md §4.9). One definition, used by the Api's JwtBearer
/// setup and by the issuer's tests, so the tests prove that issued tokens pass the real validation.
/// </summary>
public static class JwtValidation
{
    public const string Algorithm = SecurityAlgorithms.HmacSha256;
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    public static SymmetricSecurityKey CreateSigningKey(JwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var key = options.TryDecodeSigningKey()
            ?? throw new InvalidOperationException($"{JwtOptions.SectionName}:SigningKey is missing or invalid.");
        return new SymmetricSecurityKey(key);
    }

    public static TokenValidationParameters CreateParameters(JwtOptions options) => new()
    {
        ValidIssuer = options.Issuer,
        ValidAudience = options.Audience,
        IssuerSigningKey = CreateSigningKey(options),

        // Pin the algorithm: never accept "none" or a different alg than the one we sign with.
        ValidAlgorithms = [Algorithm],
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateIssuerSigningKey = true,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        RequireSignedTokens = true,
        ClockSkew = ClockSkew,
    };
}
