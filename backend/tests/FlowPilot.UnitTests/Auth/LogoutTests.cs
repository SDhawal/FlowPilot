using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.Logout;
using FlowPilot.Application.Auth.Refresh;
using FlowPilot.Application.Common;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.UnitTests.Auth;

public sealed class LogoutHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly AuthUser Ada = new(new UserSummary(Guid.CreateVersion7(), "ada@example.com", Now), "STAMP");

    private readonly FakeRefreshTokenStore _store = new();
    private readonly FakeAuthEventLog _events = new();
    private readonly FakeTimeProvider _clock = new(Now);

    [Fact]
    public async Task Ends_this_session_and_only_this_session()
    {
        var phone = await SignInAsync();
        var laptop = await SignInAsync();

        var result = await LogoutAsync(phone);

        result.Value.ShouldBeTrue();
        _store.Rows[0].RevokedReason.ShouldBe(RefreshTokenRevocationReason.Logout);
        _store.Rows[1].RevokedAt.ShouldBeNull(); // the laptop stays signed in
        _events.Events.ShouldBe([$"SessionRevoked:{_store.Rows[0].FamilyId}:Logout"]);
        laptop.ShouldNotBe(phone);
    }

    [Fact]
    public async Task Signing_out_twice_is_a_quiet_success()
    {
        var token = await SignInAsync();
        await LogoutAsync(token);

        var again = await LogoutAsync(token);

        again.Value.ShouldBeFalse();
        _events.Events.Count.ShouldBe(1); // no second event
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Unknown_tokens_succeed_without_revealing_anything(string token)
    {
        var result = await LogoutAsync(token, fromBody: true);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeFalse();
    }

    [Fact]
    public async Task Web_without_a_cookie_is_a_quiet_success()
    {
        (await LogoutAsync(null, fromBody: false)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Native_without_a_token_is_400()
    {
        var result = await LogoutAsync(null, fromBody: true);

        result.Error.Kind.ShouldBe(ErrorKind.Validation);
    }

    private async Task<string> SignInAsync() =>
        (await new SessionIssuer(_store, new FakeAccessTokenIssuer(_clock), new RefreshTokenOptions(), _clock)
            .StartFamilyAsync(Ada, CancellationToken.None)).RefreshToken;

    private Task<Result<bool>> LogoutAsync(string? token, bool fromBody = true) =>
        new LogoutHandler(new RefreshTokenRequestValidator(), _store, _events, _clock)
            .HandleAsync(new LogoutCommand(token, fromBody), CancellationToken.None);
}

public sealed class LogoutAllHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly AuthUser Ada = new(new UserSummary(Guid.CreateVersion7(), "ada@example.com", Now), "STAMP");
    private static readonly AuthUser Bob = new(new UserSummary(Guid.CreateVersion7(), "bob@example.com", Now), "STAMP-B");

    private readonly FakeRefreshTokenStore _store = new();
    private readonly FakeIdentityService _identity = new();
    private readonly FakeAuthEventLog _events = new();
    private readonly FakeTimeProvider _clock = new(Now);

    [Fact]
    public async Task Rotates_the_stamp_and_revokes_every_session_of_the_user_only()
    {
        await SignInAsync(Ada);
        await SignInAsync(Ada);
        await SignInAsync(Bob);

        var result = await CreateHandler(Ada.User.Id).HandleAsync(CancellationToken.None);

        result.Value.ShouldBe(2);
        _identity.RotatedStamps.ShouldBe([Ada.User.Id]);
        _store.Rows.Where(r => r.UserId == Ada.User.Id).ShouldAllBe(r => r.RevokedReason == RefreshTokenRevocationReason.LogoutAll);
        _store.Rows.Single(r => r.UserId == Bob.User.Id).RevokedAt.ShouldBeNull();
        _events.Events.ShouldBe(["SessionRevoked::LogoutAll"]);
    }

    [Fact]
    public async Task A_user_deleted_meanwhile_is_401_and_revokes_nothing()
    {
        await SignInAsync(Ada);
        _identity.UserExists = false;

        var result = await CreateHandler(Ada.User.Id).HandleAsync(CancellationToken.None);

        result.Error.ShouldBeSameAs(AuthErrors.SessionExpired);
        _store.Rows.ShouldAllBe(r => r.RevokedAt == null);
    }

    private Task SignInAsync(AuthUser user) =>
        new SessionIssuer(_store, new FakeAccessTokenIssuer(_clock), new RefreshTokenOptions(), _clock)
            .StartFamilyAsync(user, CancellationToken.None);

    private LogoutAllHandler CreateHandler(Guid userId) =>
        new(new SignedIn(userId), _identity, _store, _events, _clock);

    private sealed class SignedIn(Guid id) : ICurrentUser
    {
        public Guid? UserId => id;

        public Guid RequiredUserId => id;

        public Guid? SessionId => null;
    }
}
