using FlowPilot.Application.Auth;
using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>Startup check for <see cref="RefreshTokenOptions"/>. Messages name the setting.</summary>
public sealed class RefreshTokenOptionsValidator : IValidateOptions<RefreshTokenOptions>
{
    private const string Section = RefreshTokenOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, RefreshTokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (options.IdleDays is < 1 or > 90)
        {
            failures.Add($"{Section}:IdleDays must be between 1 and 90.");
        }

        if (options.AbsoluteDays < options.IdleDays || options.AbsoluteDays > 365)
        {
            failures.Add($"{Section}:AbsoluteDays must be at least IdleDays and at most 365.");
        }

        if (options.ReuseGraceSeconds is < 0 or > 120)
        {
            failures.Add($"{Section}:ReuseGraceSeconds must be between 0 and 120.");
        }

        if (options.CleanupIntervalHours is < 0 or > 168)
        {
            failures.Add($"{Section}:CleanupIntervalHours must be between 0 (sweep off) and 168.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
