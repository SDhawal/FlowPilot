using FlowPilot.Application.Auth;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// Issues HS256 access tokens with exactly the claims <c>sub sid sst jti iat exp iss aud</c> (no PII).
/// Singleton: the signing credentials are built once.
/// </summary>
public sealed class JwtAccessTokenIssuer : IAccessTokenIssuer
{
    public const string SessionIdClaim = "sid";
    public const string StampClaim = "sst";

    private readonly JwtOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SigningCredentials _credentials;

    // Without this the handler adds its own iat/nbf/exp from the system clock; we set iat and exp from
    // TimeProvider (testable), and leave out nbf (a token is valid from issue, and iat already says when).
    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };

    public JwtAccessTokenIssuer(IOptions<JwtOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options.Value;
        _timeProvider = timeProvider;
        _credentials = new SigningCredentials(JwtValidation.CreateSigningKey(_options), JwtValidation.Algorithm);
    }

    public AccessToken Issue(Guid userId, Guid sessionId, string securityStamp)
    {
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now + _options.AccessTokenLifetime;

        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = _credentials,
            Claims = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                [SessionIdClaim] = sessionId.ToString(),
                [StampClaim] = StampHasher.ToClaim(securityStamp),
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString(),
            },
        });

        return new AccessToken(token, expiresAt, (int)_options.AccessTokenLifetime.TotalSeconds);
    }
}
