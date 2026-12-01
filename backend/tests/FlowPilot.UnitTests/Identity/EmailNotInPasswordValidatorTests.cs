using FlowPilot.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace FlowPilot.UnitTests.Identity;

public sealed class EmailNotInPasswordValidatorTests
{
    private readonly EmailNotInPasswordValidator _validator = new(new AppIdentityErrorDescriber());

    [Theory]
    [InlineData("ada.lovelace@example.com", "my ada.lovelace@example.com pw")] // whole email
    [InlineData("ada.lovelace@example.com", "xx-ADA.LOVELACE-xx")] // local part, any case
    [InlineData("ada@example.com", "i-am-ada-forever")] // local part of exactly 3
    [InlineData("  ada@example.com  ", "i-am-ada-forever")] // email is trimmed first
    public async Task Rejects_a_password_containing_the_email(string email, string password)
    {
        var result = await ValidateAsync(email, password);

        result.Succeeded.ShouldBeFalse();
        var error = result.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(AppIdentityErrorDescriber.PasswordContainsEmailCode);
        error.Description.ShouldBe("Password must not contain your email address.");
    }

    [Theory]
    [InlineData("al@example.com", "totally-alright-pw")] // local part < 3: too short to be meaningful
    [InlineData("ada@example.com", "correct horse battery")]
    [InlineData(null, "correct horse battery")] // no email: nothing to compare
    [InlineData("ada@example.com", "")] // empty password: Identity's length rule reports it
    public async Task Accepts_otherwise(string? email, string password)
    {
        var result = await ValidateAsync(email, password);

        result.Succeeded.ShouldBeTrue();
    }

    private Task<IdentityResult> ValidateAsync(string? email, string password) =>
        // The validator only reads the user, so it doesn't need a UserManager.
        _validator.ValidateAsync(null!, new ApplicationUser { Email = email }, password);
}
