using System.Security.Cryptography;
using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Auth;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FlowPilot.UnitTests.Auth;

public sealed class JwtAccessTokenIssuerTests
{
    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly Guid SessionId = Guid.CreateVersion7();
    private const string Stamp = "SECURITY-STAMP";

    // The library checks lifetime against the real clock, so issue "now" (to the second, as JWT times are).
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    private readonly JwtOptions _options = new()
    {
        Issuer = "flowpilot-api",
        Audience = "flowpilot-app",
        AccessTokenMinutes = 15,
        SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    };

    private JwtAccessTokenIssuer CreateIssuer() => new(Options.Create(_options), _clock);

    [Fact]
    public async Task Issued_token_passes_the_api_validation_parameters()
    {
        var token = CreateIssuer().Issue(UserId, SessionId, Stamp);

        var result = await ValidateAsync(token.Value, JwtValidation.CreateParameters(_options));

        result.IsValid.ShouldBeTrue(result.Exception?.Message);
    }

    [Fact]
    public void Carries_exactly_the_specified_claims_and_no_pii()
    {
        var jwt = new JsonWebToken(CreateIssuer().Issue(UserId, SessionId, Stamp).Value);

        jwt.Claims.Select(c => c.Type).ShouldBe(["sub", "sid", "sst", "jti", "iat", "exp", "iss", "aud"], ignoreOrder: true);
        jwt.Subject.ShouldBe(UserId.ToString());
        jwt.GetClaim("sid").Value.ShouldBe(SessionId.ToString());
        StampHasher.MatchesClaim(Stamp, jwt.GetClaim("sst").Value).ShouldBeTrue();
        jwt.EncodedPayload.ShouldNotContain(Stamp); // only the hash, never the stamp
    }

    [Fact]
    public void Expires_15_minutes_after_issue()
    {
        var token = CreateIssuer().Issue(UserId, SessionId, Stamp);
        var jwt = new JsonWebToken(token.Value);

        token.ExpiresInSeconds.ShouldBe(900);
        token.ExpiresAt.ShouldBe(_clock.GetUtcNow().AddMinutes(15));
        jwt.IssuedAt.ShouldBe(_clock.GetUtcNow().UtcDateTime);
        jwt.ValidTo.ShouldBe(_clock.GetUtcNow().AddMinutes(15).UtcDateTime);
    }

    [Fact]
    public void Is_signed_with_hs256_and_has_no_key_id()
    {
        var jwt = new JsonWebToken(CreateIssuer().Issue(UserId, SessionId, Stamp).Value);

        jwt.Alg.ShouldBe("HS256");
        jwt.Kid.ShouldBeNullOrEmpty();
    }

    [Fact]
    public void Each_token_has_a_unique_jti()
    {
        var issuer = CreateIssuer();

        new JsonWebToken(issuer.Issue(UserId, SessionId, Stamp).Value).Id
            .ShouldNotBe(new JsonWebToken(issuer.Issue(UserId, SessionId, Stamp).Value).Id);
    }

    [Fact]
    public async Task Fails_validation_with_another_key()
    {
        var token = CreateIssuer().Issue(UserId, SessionId, Stamp);
        var otherKey = new JwtOptions
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };

        (await ValidateAsync(token.Value, JwtValidation.CreateParameters(otherKey))).IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task Fails_validation_for_another_audience()
    {
        var token = CreateIssuer().Issue(UserId, SessionId, Stamp);
        var parameters = JwtValidation.CreateParameters(_options);
        parameters.ValidAudience = "someone-else";

        (await ValidateAsync(token.Value, parameters)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task Fails_validation_once_expired_beyond_the_clock_skew()
    {
        // Issued 16 min ago, so expired 1 min ago; the skew is only 30 s. (A FakeTimeProvider can't go back.)
        var past = new FakeTimeProvider(_clock.GetUtcNow().AddMinutes(-16));
        var token = new JwtAccessTokenIssuer(Options.Create(_options), past).Issue(UserId, SessionId, Stamp);

        var result = await ValidateAsync(token.Value, JwtValidation.CreateParameters(_options));

        result.IsValid.ShouldBeFalse();
        result.Exception.ShouldBeOfType<SecurityTokenExpiredException>();
    }

    private static Task<TokenValidationResult> ValidateAsync(string token, TokenValidationParameters parameters) =>
        new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
}
