using FlowPilot.Application.Auth.Register;
using FluentValidation;

namespace FlowPilot.Application.Auth.Login;

/// <summary>
/// Only blank or over-long fields (docs/features/auth.md §4.4). No format or policy checks: those would tell an
/// attacker something ("this can't be a password here") and an old account may predate today's policy.
/// </summary>
public sealed class LoginValidator : AbstractValidator<LoginCommand>
{
    public LoginValidator()
    {
        RuleFor(c => c.Email)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Email is required.")
            .MaximumLength(RegisterValidator.MaxEmailLength)
            .WithMessage($"Email must be at most {RegisterValidator.MaxEmailLength} characters.");

        RuleFor(c => c.Password)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Password is required.")
            .MaximumLength(RegisterValidator.MaxPasswordLength)
            .WithMessage($"Password must be at most {RegisterValidator.MaxPasswordLength} characters.");
    }
}
