using FlowPilot.Application.Common;
using FluentValidation;
using FluentValidation.Results;

namespace FlowPilot.UnitTests.Common;

public sealed class ErrorTests
{
    [Theory]
    [InlineData(ErrorKind.Conflict)]
    [InlineData(ErrorKind.Unauthorized)]
    [InlineData(ErrorKind.Forbidden)]
    public void Factories_set_kind_title_and_detail(ErrorKind kind)
    {
        var error = kind switch
        {
            ErrorKind.Conflict => Error.Conflict("Title", "Detail."),
            ErrorKind.Unauthorized => Error.Unauthorized("Title", "Detail."),
            _ => Error.Forbidden("Title", "Detail."),
        };

        error.Kind.ShouldBe(kind);
        error.Title.ShouldBe("Title");
        error.Detail.ShouldBe("Detail.");
        error.FieldErrors.ShouldBeEmpty();
    }

    [Fact]
    public void Conflict_can_carry_field_errors()
    {
        var error = Error.Conflict(
            "Email already registered",
            "An account with this email already exists. Sign in instead.",
            new Dictionary<string, string[]> { ["email"] = ["An account with this email already exists."] });

        error.FieldErrors["email"].ShouldBe(["An account with this email already exists."]);
    }

    [Fact]
    public void Validation_requires_at_least_one_field_error()
    {
        Should.Throw<ArgumentException>(() => Error.Validation(new Dictionary<string, string[]>()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_title_is_rejected(string title)
    {
        Should.Throw<ArgumentException>(() => Error.Unauthorized(title, "Detail."));
    }

    [Fact]
    public void ToError_keeps_every_failed_rule_per_field_in_camelCase()
    {
        var result = new SampleValidator().Validate(new SampleRequest(Email: "", Password: "short"));

        var error = result.ToError();

        error.Kind.ShouldBe(ErrorKind.Validation);
        error.FieldErrors.Keys.ShouldBe(["email", "password"], ignoreOrder: true);
        error.FieldErrors["email"].ShouldBe(["Email is required.", "Email must contain @."]);
        error.FieldErrors["password"].ShouldBe(["Password must be at least 12 characters."]);
    }

    [Fact]
    public void ToError_on_a_valid_result_throws()
    {
        Should.Throw<InvalidOperationException>(() => new ValidationResult().ToError());
    }

    private sealed record SampleRequest(string Email, string Password);

    private sealed class SampleValidator : AbstractValidator<SampleRequest>
    {
        public SampleValidator()
        {
            RuleFor(r => r.Email).NotEmpty().WithMessage("Email is required.");
            RuleFor(r => r.Email).Must(e => e.Contains('@', StringComparison.Ordinal)).WithMessage("Email must contain @.");
            RuleFor(r => r.Password).MinimumLength(12).WithMessage("Password must be at least 12 characters.");
        }
    }
}
