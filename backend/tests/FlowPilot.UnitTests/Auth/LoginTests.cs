using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.Login;
using FlowPilot.Application.Common;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.UnitTests.Auth;

public sealed class LoginValidatorTests
{
    private readonly LoginValidator _validator = new();

    [Fact]
    public void Accepts_any_non_blank_values_within_limits()
    {
        // No format or policy check at sign-in: "x" might be an old account's real password.
        _validator.Validate(new LoginCommand("not-even-an-email", "x")).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Blank_fields_are_required()
    {
        var errors = _validator.Validate(new LoginCommand("", "")).ToError().FieldErrors;

        errors["email"].ShouldBe(["Email is required."]);
        errors["password"].ShouldBe(["Password is required."]);
    }

    [Fact]
    public void Over_long_fields_are_rejected()
    {
        var errors = _validator.Validate(new LoginCommand(new string('e', 255), new string('p', 129))).ToError().FieldErrors;

        errors["email"].ShouldBe(["Email must be at most 254 characters."]);
        errors["password"].ShouldBe(["Password must be at most 128 characters."]);
    }
}

public sealed class LoginHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly AuthUser Ada = new(new UserSummary(Guid.CreateVersion7(), "ada@example.com", Now), "STAMP");

    private readonly FakeIdentityService _identity = new();
    private readonly FakeRefreshTokenStore _store = new();
    private readonly FakeTimeProvider _clock = new(Now);

    [Fact]
    public async Task Wrong_credentials_are_the_generic_401_and_start_nothing()
    {
        _identity.VerifyResult = null; // unknown email, wrong password or locked: indistinguishable here

        var result = await CreateHandler().HandleAsync(new LoginCommand("ada@example.com", "nope"), CancellationToken.None);

        result.Error.ShouldBeSameAs(AuthErrors.InvalidCredentials);
        _store.Added.ShouldBeEmpty();
    }

    [Fact]
    public async Task Blank_fields_are_400_without_checking_a_password()
    {
        var result = await CreateHandler().HandleAsync(new LoginCommand("", ""), CancellationToken.None);

        result.Error.Kind.ShouldBe(ErrorKind.Validation);
        _identity.VerifyCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Every_sign_in_starts_a_new_family()
    {
        _identity.VerifyResult = Ada;
        var handler = CreateHandler();

        var first = await handler.HandleAsync(new LoginCommand("ada@example.com", "pw"), CancellationToken.None);
        var second = await handler.HandleAsync(new LoginCommand("ada@example.com", "pw"), CancellationToken.None);

        first.IsSuccess.ShouldBeTrue();
        second.IsSuccess.ShouldBeTrue();
        _store.Added.Select(t => t.FamilyId).Distinct().Count().ShouldBe(2);
        _store.Rows.ShouldAllBe(r => r.RevokedAt == null); // separate devices stay signed in
    }

    [Fact]
    public async Task Signing_in_again_on_a_browser_replaces_its_previous_session()
    {
        _identity.VerifyResult = Ada;
        var handler = CreateHandler();
        var previous = (await handler.HandleAsync(new LoginCommand("ada@example.com", "pw"), CancellationToken.None)).Value;
        var previousFamily = _store.Added[0].FamilyId;

        await handler.HandleAsync(new LoginCommand("ada@example.com", "pw", previous.RefreshToken), CancellationToken.None);

        var old = _store.Rows.Single(r => r.FamilyId == previousFamily);
        old.RevokedReason.ShouldBe(RefreshTokenRevocationReason.Replaced);
        _store.Rows.Count(r => r.RevokedAt == null).ShouldBe(1); // only the new session is alive
    }

    [Fact]
    public async Task A_wrong_password_never_signs_the_browser_out()
    {
        _identity.VerifyResult = Ada;
        var handler = CreateHandler();
        var previous = (await handler.HandleAsync(new LoginCommand("ada@example.com", "pw"), CancellationToken.None)).Value;
        _identity.VerifyResult = null;

        await handler.HandleAsync(new LoginCommand("ada@example.com", "wrong", previous.RefreshToken), CancellationToken.None);

        _store.Rows.ShouldHaveSingleItem().RevokedAt.ShouldBeNull();
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // well-formed but unknown
    public async Task An_unusable_previous_cookie_is_simply_ignored(string cookie)
    {
        _identity.VerifyResult = Ada;

        var result = await CreateHandler().HandleAsync(new LoginCommand("ada@example.com", "pw", cookie), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    private LoginHandler CreateHandler() => new(
        new LoginValidator(),
        _identity,
        _store,
        new SessionIssuer(_store, new FakeAccessTokenIssuer(_clock), new RefreshTokenOptions(), _clock),
        _clock);
}
