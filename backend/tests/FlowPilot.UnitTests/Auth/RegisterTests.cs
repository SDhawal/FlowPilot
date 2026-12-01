using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.Register;
using FlowPilot.Application.Common;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.UnitTests.Auth;

public sealed class RegisterValidatorTests
{
    private readonly RegisterValidator _validator = new();

    [Theory]
    [InlineData("ada@example.com")]
    [InlineData("a.b+tag@sub.example.co.uk")]
    public void Accepts_ordinary_addresses(string email)
    {
        _validator.Validate(new RegisterCommand(email, "x")).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData("", "Email is required.")]
    [InlineData("ada", "Enter a valid email address.")]
    [InlineData("ada@example", "Enter a valid email address.")]
    [InlineData("a da@example.com", "Enter a valid email address.")]
    [InlineData("ada@@example.com", "Enter a valid email address.")]
    public void Reports_one_message_per_email_problem(string email, string message)
    {
        var errors = _validator.Validate(new RegisterCommand(email, "x")).ToError().FieldErrors;

        errors["email"].ShouldBe([message]); // cascade stop: an empty email isn't also "invalid"
    }

    [Fact]
    public void Email_longer_than_254_is_rejected_before_the_regex_runs()
    {
        var email = new string('a', 250) + "@x.io"; // 255

        _validator.Validate(new RegisterCommand(email, "x")).ToError().FieldErrors["email"]
            .ShouldBe(["Email must be at most 254 characters."]);
    }

    [Theory]
    [InlineData("", "Password is required.")]
    [InlineData(null, "Password must be at most 128 characters.")] // 129 chars, built below
    public void Reports_password_shape_problems(string? password, string message)
    {
        password ??= new string('p', 129);

        _validator.Validate(new RegisterCommand("ada@example.com", password)).ToError().FieldErrors["password"]
            .ShouldBe([message]);
    }

    [Fact]
    public void A_128_character_password_is_allowed()
    {
        _validator.Validate(new RegisterCommand("ada@example.com", new string('p', 128))).IsValid.ShouldBeTrue();
    }
}

public sealed class RegisterHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly AuthUser Ada = new(new UserSummary(Guid.CreateVersion7(), "ada@example.com", Now), "STAMP");

    private readonly FakeIdentityService _identity = new();
    private readonly FakeRefreshTokenStore _store = new();
    private readonly FakeTimeProvider _clock = new(Now);

    [Fact]
    public async Task Success_creates_the_user_and_starts_a_new_family()
    {
        _identity.CreateResult = Ada;

        var result = await CreateHandler().HandleAsync(new RegisterCommand("ada@example.com", "correct horse battery"), CancellationToken.None);

        var session = result.Value;
        var row = _store.Added.ShouldHaveSingleItem();
        row.UserId.ShouldBe(Ada.User.Id);
        row.StampHash.ShouldBe(StampHasher.Hash("STAMP"));
        row.ExpiresAt.ShouldBe(Now.AddDays(14));
        row.FamilyExpiresAt.ShouldBe(Now.AddDays(90));
        RefreshTokenFactory.TryHash(session.RefreshToken, out var hash).ShouldBeTrue();
        row.TokenHash.ShouldBe(hash); // the store gets the hash; the raw token only goes to the client
        session.AccessToken.Value.ShouldBe($"access:{Ada.User.Id}:{row.FamilyId}:STAMP"); // sid = family
        session.RefreshTokenExpiresAt.ShouldBe(row.ExpiresAt);
        session.User.ShouldBe(Ada.User);
    }

    [Fact]
    public async Task Reports_email_and_password_policy_failures_together()
    {
        _identity.PasswordPolicyErrors = ["Password must be at least 12 characters."];

        var result = await CreateHandler().HandleAsync(new RegisterCommand("not-an-email", "short"), CancellationToken.None);

        result.Error.Kind.ShouldBe(ErrorKind.Validation);
        result.Error.FieldErrors["email"].ShouldBe(["Enter a valid email address."]);
        result.Error.FieldErrors["password"].ShouldBe(["Password must be at least 12 characters."]);
        _identity.CreateCalls.ShouldBe(0);
        _store.Added.ShouldBeEmpty();
    }

    [Fact]
    public async Task Skips_the_policy_for_a_password_that_failed_its_shape_check()
    {
        var result = await CreateHandler().HandleAsync(new RegisterCommand("ada@example.com", ""), CancellationToken.None);

        result.Error.FieldErrors["password"].ShouldBe(["Password is required."]);
        _identity.PolicyCalls.ShouldBe(0);
    }

    [Fact]
    public async Task A_taken_email_is_a_conflict_and_starts_no_session()
    {
        _identity.CreateResult = AuthErrors.EmailAlreadyRegistered;

        var result = await CreateHandler().HandleAsync(new RegisterCommand("ada@example.com", "correct horse battery"), CancellationToken.None);

        result.Error.ShouldBeSameAs(AuthErrors.EmailAlreadyRegistered);
        _store.Added.ShouldBeEmpty();
    }

    private RegisterHandler CreateHandler() => new(
        new RegisterValidator(),
        _identity,
        new SessionIssuer(_store, new FakeAccessTokenIssuer(_clock), new RefreshTokenOptions(), _clock));
}
