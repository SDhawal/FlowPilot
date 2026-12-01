using FluentValidation.Results;

namespace FlowPilot.Application.Common;

public static class ValidationResultExtensions
{
    /// <summary>
    /// Turns a failed FluentValidation result into a validation <see cref="Error"/>, keeping
    /// <b>every</b> failed rule per field (the client shows all of them at once).
    /// Field names become camelCase so they match the JSON request (<c>Email</c> → <c>email</c>).
    /// </summary>
    public static Error ToError(this ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsValid)
        {
            throw new InvalidOperationException("Can't turn a successful validation into an error.");
        }

        var fieldErrors = result.Errors
            .GroupBy(failure => ToCamelCase(failure.PropertyName), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(failure => failure.ErrorMessage).Distinct(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);

        return Error.Validation(fieldErrors);
    }

    private static string ToCamelCase(string name) =>
        string.IsNullOrEmpty(name) || char.IsLower(name[0])
            ? name
            : string.Concat(char.ToLowerInvariant(name[0]).ToString(), name.AsSpan(1));
}
