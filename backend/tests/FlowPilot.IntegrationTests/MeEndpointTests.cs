using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Auth;
using FlowPilot.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// <c>GET /api/me</c> and the per-request session check (docs/features/auth.md §4.8–4.9): every way a token
/// can be dead must give the same 401, and a database outage must fail closed (500), never let a request through.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MeEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private const string UnreachableConnectionString =
        "Host=127.0.0.1;Port=1;Database=flowpilot;Username=x;Password=x;Timeout=2;Command Timeout=2";

    private static readonly JwtOptions Jwt = new()
    {
        Issuer = "flowpilot-api",
        Audience = "flowpilot-app",
        AccessTokenMinutes = 15,
        SigningKey = ApiFactory.TestSigningKey,
    };

    private readonly ApiFactory _factory = new(postgres.ConnectionString);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Valid_session_returns_exactly_the_three_user_properties()
    {
        var session = await SeedSessionAsync();

        using var response = await GetMeAsync(session.AccessToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.EnumerateObject().Select(p => p.Name).ShouldBe(["id", "email", "createdAt"]);
        body.GetProperty("id").GetGuid().ShouldBe(session.User.Id);
        body.GetProperty("email").GetString().ShouldBe(session.User.Email);
    }

    [Fact]
    public async Task No_token_is_a_401_problem_with_a_plain_bearer_challenge()
    {
        using var response = await GetMeAsync(token: null);

        await AssertUnauthorizedAsync(response, expectedChallenge: "Bearer");
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("eyJhbGciOiJub25lIn0.eyJzdWIiOiIxIn0.")] // alg "none"
    public async Task Malformed_or_unsigned_tokens_are_rejected(string token)
    {
        using var response = await GetMeAsync(token);

        await AssertUnauthorizedAsync(response);
    }

    [Fact]
    public async Task Token_signed_with_another_key_is_rejected()
    {
        var session = await SeedSessionAsync();
        var otherKey = new JwtOptions
        {
            Issuer = Jwt.Issuer,
            Audience = Jwt.Audience,
            SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        var token = new JwtAccessTokenIssuer(Options.Create(otherKey), TimeProvider.System)
            .Issue(session.User.Id, session.FamilyId, session.User.SecurityStamp!).Value;

        await AssertUnauthorizedAsync(await GetMeAsync(token));
    }

    [Fact]
    public async Task Expired_token_is_rejected()
    {
        var session = await SeedSessionAsync();
        var issuedLongAgo = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-20));
        var token = new JwtAccessTokenIssuer(Options.Create(Jwt), issuedLongAgo)
            .Issue(session.User.Id, session.FamilyId, session.User.SecurityStamp!).Value;

        await AssertUnauthorizedAsync(await GetMeAsync(token));
    }

    [Fact]
    public async Task Signed_out_session_is_rejected_immediately()
    {
        var session = await SeedSessionAsync();
        await RevokeFamilyAsync(session.FamilyId);

        await AssertUnauthorizedAsync(await GetMeAsync(session.AccessToken));
    }

    [Fact]
    public async Task Idle_expired_session_is_rejected()
    {
        var session = await SeedSessionAsync(refreshExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));

        await AssertUnauthorizedAsync(await GetMeAsync(session.AccessToken));
    }

    [Fact]
    public async Task Changed_security_stamp_rejects_existing_tokens()
    {
        var session = await SeedSessionAsync();
        await using (var db = postgres.CreateDbContext())
        {
            await db.Users.Where(u => u.Id == session.User.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "NEW-STAMP"), Ct);
        }

        await AssertUnauthorizedAsync(await GetMeAsync(session.AccessToken));
    }

    [Fact]
    public async Task Deleted_user_is_rejected_immediately()
    {
        var session = await SeedSessionAsync();
        await using (var db = postgres.CreateDbContext())
        {
            await db.Users.Where(u => u.Id == session.User.Id).ExecuteDeleteAsync(Ct);
        }

        await AssertUnauthorizedAsync(await GetMeAsync(session.AccessToken));
    }

    [Fact]
    public async Task Token_for_another_users_session_is_rejected()
    {
        // A valid token whose sid belongs to someone else's family: the check is keyed by user AND family.
        var mine = await SeedSessionAsync();
        var theirs = await SeedSessionAsync();
        var token = new JwtAccessTokenIssuer(Options.Create(Jwt), TimeProvider.System)
            .Issue(mine.User.Id, theirs.FamilyId, mine.User.SecurityStamp!).Value;

        await AssertUnauthorizedAsync(await GetMeAsync(token));
    }

    [Theory]
    [InlineData("sst")]
    [InlineData("sid")]
    [InlineData("sub")]
    public async Task Token_missing_a_required_claim_is_rejected(string missing)
    {
        var session = await SeedSessionAsync();
        var claims = new Dictionary<string, object>
        {
            ["sub"] = session.User.Id.ToString(),
            ["sid"] = session.FamilyId.ToString(),
            ["sst"] = StampHasher.ToClaim(session.User.SecurityStamp!),
            ["jti"] = Guid.NewGuid().ToString(),
        };
        claims.Remove(missing);

        await AssertUnauthorizedAsync(await GetMeAsync(SignToken(claims)));
    }

    [Fact]
    public async Task Database_outage_fails_closed_with_500()
    {
        var session = await SeedSessionAsync();
        await using var unreachable = new ApiFactory(UnreachableConnectionString);
        using var client = unreachable.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        using var response = await client.SendAsync(request, Ct);

        // Not 401: the client must not sign out because the database blinked. Not 200: no unchecked access.
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<HttpResponseMessage> GetMeAsync(string? token)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request, Ct);
    }

    private async Task AssertUnauthorizedAsync(HttpResponseMessage response, string expectedChallenge = "Bearer error=\"invalid_token\"")
    {
        using (response)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.ToString().ShouldBe(expectedChallenge); // never an error_description
            response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            problem.GetProperty("status").GetInt32().ShouldBe(401);
        }
    }

    private async Task<Session> SeedSessionAsync(DateTimeOffset? refreshExpiresAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
        };
        var familyId = Guid.CreateVersion7();

        await using var db = postgres.CreateDbContext();
        db.Users.Add(user);
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            FamilyId = familyId,
            TokenHash = RandomNumberGenerator.GetBytes(32),
            StampHash = StampHasher.Hash(user.SecurityStamp),
            CreatedAt = now,
            ExpiresAt = refreshExpiresAt ?? now.AddDays(14),
            FamilyExpiresAt = now.AddDays(90),
        });
        await db.SaveChangesAsync(Ct);

        var accessToken = new JwtAccessTokenIssuer(Options.Create(Jwt), TimeProvider.System)
            .Issue(user.Id, familyId, user.SecurityStamp).Value;
        return new Session(user, familyId, accessToken);
    }

    private async Task RevokeFamilyAsync(Guid familyId)
    {
        await using var db = postgres.CreateDbContext();
        await db.RefreshTokens.Where(t => t.FamilyId == familyId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow)
                    .SetProperty(t => t.RevokedReason, RefreshTokenRevocationReason.Logout),
                Ct);
    }

    private static string SignToken(Dictionary<string, object> claims) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Jwt.Issuer,
            Audience = Jwt.Audience,
            Expires = DateTime.UtcNow.AddMinutes(10),
            Claims = claims,
            SigningCredentials = new SigningCredentials(JwtValidation.CreateSigningKey(Jwt), SecurityAlgorithms.HmacSha256),
        });

    private sealed record Session(ApplicationUser User, Guid FamilyId, string AccessToken);
}
