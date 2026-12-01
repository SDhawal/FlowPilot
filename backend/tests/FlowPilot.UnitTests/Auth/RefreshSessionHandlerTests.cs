using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.Refresh;
using FlowPilot.Application.Common;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.UnitTests.Auth;

/// <summary>Every branch of the refresh algorithm (docs/features/auth.md §4.5, §8.1) against the in-memory store.</summary>
public sealed class RefreshSessionHandlerTests
{
    private static readonly DateTimeOffset SignIn = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly AuthUser Ada = new(new UserSummary(Guid.CreateVersion7(), "ada@example.com", SignIn), "STAMP");

    private readonly FakeRefreshTokenStore _store = new();
    private readonly FakeAuthEventLog _events = new();
    private readonly FakeTimeProvider _clock = new(SignIn);

    public RefreshSessionHandlerTests()
    {
        _store.Owners[Ada.User.Id] = Ada;
    }

    [Fact]
    public async Task Active_token_rotates_into_a_successor_in_the_same_family()
    {
        var (token, row) = await SignInAsync();
        _clock.Advance(TimeSpan.FromDays(3));

        var session = (await RefreshAsync(token)).Value;

        var old = _store.RowFor(row.Id);
        old.RevokedReason.ShouldBe(RefreshTokenRevocationReason.Rotated);
        var successor = _store.Rows.Single(r => r.RevokedAt == null);
        old.ReplacedById.ShouldBe(successor.Id);
        successor.FamilyId.ShouldBe(row.FamilyId);
        successor.StampHash.ShouldBe(row.StampHash);
        successor.ExpiresAt.ShouldBe(_clock.GetUtcNow().AddDays(14)); // idle window slides
        successor.FamilyExpiresAt.ShouldBe(row.FamilyExpiresAt); // absolute cap doesn't
        session.RefreshToken.ShouldNotBe(token);
        session.AccessToken.Value.ShouldBe($"access:{Ada.User.Id}:{row.FamilyId}:STAMP");
        _events.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task Near_the_absolute_cap_the_new_token_expires_with_the_family()
    {
        // A family kept alive by steady use: refresh every 10 days (inside the 14-day idle window) up to day 88.
        var (token, row) = await SignInAsync();
        for (var day = 10; day <= 80; day += 10)
        {
            _clock.SetUtcNow(SignIn.AddDays(day));
            token = (await RefreshAsync(token)).Value.RefreshToken;
        }

        _clock.SetUtcNow(row.FamilyExpiresAt.AddDays(-2));
        var last = await RefreshAsync(token);

        last.Value.RefreshTokenExpiresAt.ShouldBe(row.FamilyExpiresAt); // min(day 102, day 90)
        _store.Rows.Single(r => r.RevokedAt == null).ExpiresAt.ShouldBe(row.FamilyExpiresAt);

        _clock.SetUtcNow(row.FamilyExpiresAt);
        (await RefreshAsync(last.Value.RefreshToken)).Error.ShouldBeSameAs(AuthErrors.SessionExpired); // the cap holds
    }

    [Fact]
    public async Task Losing_the_rotation_race_takes_the_grace_path()
    {
        var (token, row) = await SignInAsync();
        _store.LoseNextRotation = true; // another tab rotated this token a moment ago

        var result = await RefreshAsync(token);

        result.IsSuccess.ShouldBeTrue();
        _store.Rows.Count(r => r.FamilyId == row.FamilyId && r.RevokedAt == null).ShouldBe(2); // winner + our sibling
        _events.Events.ShouldBe([$"GraceReuse:{row.FamilyId}"]);
    }

    [Fact]
    public async Task Losing_the_race_to_a_sign_out_everywhere_issues_nothing()
    {
        // Review finding (MAJOR 1): request B loses the rotation race; meanwhile the user signs out everywhere,
        // which changes the stamp. B's second read sees the NEW stamp. It must not mint a token signed with it.
        var (token, _) = await SignInAsync();
        _store.LoseNextRotation = true;
        _store.WhileLosingRotation = () => _store.Owners[Ada.User.Id] = Ada with { SecurityStamp = "NEW-STAMP" };

        var result = await RefreshAsync(token);

        result.Error.ShouldBeSameAs(AuthErrors.SessionExpired);
        _store.Added.Count.ShouldBe(1); // only the original sign-in; no sibling was inserted
        _events.Events.ShouldNotContain(e => e.StartsWith("GraceReuse", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reuse_inside_the_grace_window_gets_a_sibling()
    {
        var (token, row) = await SignInAsync();
        await RefreshAsync(token);
        _clock.Advance(TimeSpan.FromSeconds(30)); // exactly at the edge still counts

        var again = await RefreshAsync(token);

        again.IsSuccess.ShouldBeTrue();
        _store.Rows.Count(r => r.FamilyId == row.FamilyId && r.RevokedAt == null).ShouldBe(2);
        _events.Events.ShouldBe([$"GraceReuse:{row.FamilyId}"]);
    }

    [Fact]
    public async Task Reuse_after_the_grace_window_revokes_the_whole_family()
    {
        var (token, row) = await SignInAsync();
        var current = (await RefreshAsync(token)).Value.RefreshToken;
        _clock.Advance(TimeSpan.FromSeconds(31));

        var reused = await RefreshAsync(token);

        reused.Error.ShouldBeSameAs(AuthErrors.SessionExpired);
        _store.Rows.Where(r => r.FamilyId == row.FamilyId).ShouldAllBe(r => r.RevokedAt != null);
        _store.Rows.Single(r => r.RevokedReason == RefreshTokenRevocationReason.ReuseDetected).ShouldNotBeNull();
        _events.Events.ShouldBe([$"ReuseDetected:{row.FamilyId}"]);
        (await RefreshAsync(current)).Error.ShouldBeSameAs(AuthErrors.SessionExpired); // the legitimate one dies too
    }

    [Fact]
    public async Task Reuse_inside_the_window_of_an_already_dead_family_is_still_reuse()
    {
        var (token, row) = await SignInAsync();
        await RefreshAsync(token);
        await _store.RevokeFamilyAsync(row.FamilyId, RefreshTokenRevocationReason.Logout, _clock.GetUtcNow(), CancellationToken.None);

        var result = await RefreshAsync(token);

        result.Error.ShouldBeSameAs(AuthErrors.SessionExpired);
        _events.Events.ShouldBe([$"ReuseDetected:{row.FamilyId}"]);
    }

    [Theory]
    [InlineData(RefreshTokenRevocationReason.Logout)]
    [InlineData(RefreshTokenRevocationReason.LogoutAll)]
    [InlineData(RefreshTokenRevocationReason.Replaced)]
    [InlineData(RefreshTokenRevocationReason.ReuseDetected)]
    public async Task A_token_revoked_on_purpose_is_401_without_further_action(RefreshTokenRevocationReason reason)
    {
        var (token, row) = await SignInAsync();
        await _store.RevokeFamilyAsync(row.FamilyId, reason, _clock.GetUtcNow(), CancellationToken.None);

        var result = await RefreshAsync(token);

        result.Error.ShouldBeSameAs(AuthErrors.SessionExpired);
        _store.RowFor(row.Id).RevokedReason.ShouldBe(reason); // unchanged
        _events.Events.ShouldBeEmpty(); // not an alarm: the user did this
    }

    [Fact]
    public async Task An_idle_expired_token_is_401()
    {
        var (token, _) = await SignInAsync();
        _clock.Advance(TimeSpan.FromDays(14));

        (await RefreshAsync(token)).Error.ShouldBeSameAs(AuthErrors.SessionExpired);
    }

    [Fact]
    public async Task A_changed_security_stamp_kills_the_family()
    {
        var (token, _) = await SignInAsync();
        _store.Owners[Ada.User.Id] = Ada with { SecurityStamp = "NEW-STAMP" }; // e.g. sign out everywhere

        (await RefreshAsync(token)).Error.ShouldBeSameAs(AuthErrors.SessionExpired);
        _store.Rows.ShouldHaveSingleItem().RevokedAt.ShouldBeNull(); // nothing to rotate or revoke
    }

    [Fact]
    public async Task A_deleted_owner_is_401()
    {
        var (token, _) = await SignInAsync();
        _store.Owners.Remove(Ada.User.Id);

        (await RefreshAsync(token)).Error.ShouldBeSameAs(AuthErrors.SessionExpired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("junk")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // well-formed, unknown
    public async Task Unusable_or_unknown_tokens_are_401(string? token)
    {
        (await RefreshAsync(token, fromBody: false)).Error.ShouldBeSameAs(AuthErrors.SessionExpired);
    }

    [Theory]
    [InlineData(null, "Refresh token is required.")]
    [InlineData("", "Refresh token is required.")]
    [InlineData("x129", "Refresh token must be at most 128 characters.")]
    public async Task Native_body_must_carry_a_token_of_sane_length(string? token, string message)
    {
        if (token == "x129")
        {
            token = new string('x', 129);
        }

        var result = await RefreshAsync(token, fromBody: true);

        result.Error.Kind.ShouldBe(ErrorKind.Validation);
        result.Error.FieldErrors["refreshToken"].ShouldBe([message]);
    }

    private async Task<(string Token, NewRefreshToken Row)> SignInAsync()
    {
        var issuer = new SessionIssuer(_store, new FakeAccessTokenIssuer(_clock), new RefreshTokenOptions(), _clock);
        var session = await issuer.StartFamilyAsync(Ada, CancellationToken.None);
        return (session.RefreshToken, _store.Added[^1]);
    }

    private Task<Result<IssuedSession>> RefreshAsync(string? token, bool fromBody = true) =>
        new RefreshSessionHandler(
                new RefreshTokenRequestValidator(),
                _store,
                new FakeAccessTokenIssuer(_clock),
                _events,
                new RefreshTokenOptions(),
                _clock)
            .HandleAsync(new RefreshSessionCommand(token, fromBody), CancellationToken.None);
}
