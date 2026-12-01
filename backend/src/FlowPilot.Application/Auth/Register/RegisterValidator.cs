using FluentValidation;

namespace FlowPilot.Application.Auth.Register;

/// <summary>
/// Shape checks for registration (docs/features/auth.md §4.3, §7.2). The password <em>policy</em> (minimum 12,
/// unique characters, no email) is Identity's, so it lives in one place; the handler merges both results.
/// </summary>
public sealed class RegisterValidator : AbstractValidator<RegisterCommand>
{
    public const int MaxEmailLength = 254;
    public const int MaxPasswordLength = 128;

    // Deliberately loose: "something@something.something" with no spaces. Real proof of an address is a
    // confirmation email, which is out of scope. Length is checked first, so the regex never sees long input.
    private const string EmailPattern = @"^[^@\s]+@[^@\s]+\.[^@\s]+$";

    public RegisterValidator()
    {
        RuleFor(c => c.Email)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Email is required.")
            .MaximumLength(MaxEmailLength).WithMessage($"Email must be at most {MaxEmailLength} characters.")
            .Matches(EmailPattern).WithMessage("Enter a valid email address.");

        RuleFor(c => c.Password)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Password is required.")
            .MaximumLength(MaxPasswordLength).WithMessage($"Password must be at most {MaxPasswordLength} characters.");
    }
}
