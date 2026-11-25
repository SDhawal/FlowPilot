using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;
using FlowPilot.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace FlowPilot.UnitTests.Identity;

public sealed class IdentityErrorMapperTests
{
    private static readonly AppIdentityErrorDescriber Describer = new();

    [Fact]
    public void Duplicate_email_becomes_the_fixed_conflict()
    {
        var error = IdentityErrorMapper.ToError([Describer.DuplicateEmail("ada@example.com")]);

        error.ShouldBeSameAs(AuthErrors.EmailAlreadyRegistered);
    }

    [Fact]
    public void Duplicate_user_name_wins_over_other_errors_and_never_echoes_the_address()
    {
        var error = IdentityErrorMapper.ToError(
            [Describer.PasswordTooShort(12), Describer.DuplicateUserName("ada@example.com")]);

        error.Kind.ShouldBe(ErrorKind.Conflict);
        error.FieldErrors[AuthErrors.EmailField].ShouldBe(["An account with this email already exists."]);
        error.Detail.ShouldNotContain("ada@example.com");
    }

    [Fact]
    public void Password_rules_go_under_password_and_the_rest_under_email()
    {
        var error = IdentityErrorMapper.ToError(
        [
            Describer.PasswordTooShort(12),
            Describer.PasswordRequiresUniqueChars(4),
            Describer.PasswordContainsEmail(),
            Describer.InvalidEmail("nope"),
        ]);

        error.Kind.ShouldBe(ErrorKind.Validation);
        error.FieldErrors[AuthErrors.PasswordField].Length.ShouldBe(3);
        error.FieldErrors[AuthErrors.EmailField].ShouldHaveSingleItem();
    }

    [Fact]
    public void An_empty_error_list_is_a_bug()
    {
        Should.Throw<ArgumentException>(() => IdentityErrorMapper.ToError(Array.Empty<IdentityError>()));
    }
}
