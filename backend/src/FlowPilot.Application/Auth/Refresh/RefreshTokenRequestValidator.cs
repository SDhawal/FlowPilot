using FluentValidation;

namespace FlowPilot.Application.Auth.Refresh;

/// <summary>
/// Body checks for native refresh and logout (docs/features/auth.md §4.5, §7.2): present and at most 128 characters.
/// Anything within that limit that isn't one of our tokens is a 401, decided without touching the database.
/// </summary>
public sealed class RefreshTokenRequestValidator : AbstractValidator<RefreshSessionCommand>
{
    public const int MaxLength = 128;

    public RefreshTokenRequestValidator()
    {
        RuleFor(c => c.RefreshToken)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Refresh token is required.")
            .MaximumLength(MaxLength).WithMessage($"Refresh token must be at most {MaxLength} characters.");
    }
}
