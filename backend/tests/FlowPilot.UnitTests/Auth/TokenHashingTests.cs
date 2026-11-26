using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using FlowPilot.Application.Auth;

namespace FlowPilot.UnitTests.Auth;

public sealed class RefreshTokenFactoryTests
{
    [Fact]
    public void Creates_43_char_base64url_token_and_its_sha256_hash()
    {
        var generated = RefreshTokenFactory.Create();

        generated.Token.Length.ShouldBe(43);
        generated.Token.ShouldNotContain("+");
        generated.Token.ShouldNotContain("/");
        generated.Token.ShouldNotContain("=");
        generated.Hash.ShouldBe(SHA256.HashData(Base64Url.DecodeFromChars(generated.Token)));
    }

    [Fact]
    public void Two_tokens_differ()
    {
        RefreshTokenFactory.Create().Token.ShouldNotBe(RefreshTokenFactory.Create().Token);
    }

    [Fact]
    public void TryHash_gives_the_stored_hash_for_a_presented_token()
    {
        var generated = RefreshTokenFactory.Create();

        RefreshTokenFactory.TryHash(generated.Token, out var hash).ShouldBeTrue();

        hash.ShouldBe(generated.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a token")]
    [InlineData("!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!")] // 43 chars, not base64url
    public void TryHash_rejects_junk(string? token)
    {
        RefreshTokenFactory.TryHash(token, out var hash).ShouldBeFalse();
        hash.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(31)] // 42 chars
    [InlineData(33)] // 44 chars
    public void TryHash_rejects_tokens_of_the_wrong_size(int bytes)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

        RefreshTokenFactory.TryHash(token, out _).ShouldBeFalse();
    }

    [Fact]
    public void ToString_never_shows_the_token()
    {
        var generated = RefreshTokenFactory.Create();

        generated.ToString().ShouldNotContain(generated.Token);
    }
}

public sealed class StampHasherTests
{
    [Fact]
    public void Hash_is_the_first_16_bytes_of_sha256()
    {
        var hash = StampHasher.Hash("STAMP-1");

        hash.Length.ShouldBe(16);
        hash.ShouldBe(SHA256.HashData(Encoding.UTF8.GetBytes("STAMP-1"))[..16]);
    }

    [Fact]
    public void Hash_is_deterministic_and_different_stamps_differ()
    {
        StampHasher.Hash("STAMP-1").ShouldBe(StampHasher.Hash("STAMP-1"));
        StampHasher.Hash("STAMP-1").ShouldNotBe(StampHasher.Hash("STAMP-2"));
    }

    [Fact]
    public void Claim_round_trips_and_is_22_chars()
    {
        var claim = StampHasher.ToClaim("STAMP-1");

        claim.Length.ShouldBe(22);
        StampHasher.MatchesClaim("STAMP-1", claim).ShouldBeTrue();
        StampHasher.MatchesClaim("STAMP-2", claim).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("%%%")]
    [InlineData("!!!!!!!!!!!!!!!!!!!!!!")] // right length (22), invalid characters: must not throw
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // too long
    public void Malformed_claims_never_match(string? claim)
    {
        StampHasher.MatchesClaim("STAMP-1", claim).ShouldBeFalse();
    }

    [Fact]
    public void Matches_checks_a_stored_hash()
    {
        StampHasher.Matches("STAMP-1", StampHasher.Hash("STAMP-1")).ShouldBeTrue();
        StampHasher.Matches("STAMP-1", StampHasher.Hash("STAMP-2")).ShouldBeFalse();
        StampHasher.Matches("STAMP-1", new byte[15]).ShouldBeFalse();
    }
}

public sealed class RefreshTokenLifetimeTests
{
    private static readonly DateTimeOffset SignIn = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);
    private static readonly RefreshTokenOptions Options = new(); // 14 days idle, 90 absolute

    [Fact]
    public void New_family_gets_idle_expiry_and_absolute_cap()
    {
        var (expiresAt, familyExpiresAt) = RefreshTokenLifetime.ForNewFamily(SignIn, Options);

        expiresAt.ShouldBe(SignIn.AddDays(14));
        familyExpiresAt.ShouldBe(SignIn.AddDays(90));
    }

    [Fact]
    public void Mid_life_rotation_slides_the_idle_expiry()
    {
        var now = SignIn.AddDays(30);

        RefreshTokenLifetime.Next(now, SignIn.AddDays(90), Options).ShouldBe(now.AddDays(14));
    }

    [Fact]
    public void Near_the_cap_expiry_stops_at_the_family_cap()
    {
        var cap = SignIn.AddDays(90);
        var now = cap.AddDays(-3);

        RefreshTokenLifetime.Next(now, cap, Options).ShouldBe(cap);
    }
}
