namespace FlowPilot.Application.Common;

/// <summary>
/// An expected failure, described in words safe to show the user. The Api turns it into
/// RFC 7807 problem details: <see cref="Title"/> → <c>title</c>, <see cref="Detail"/> → <c>detail</c>,
/// <see cref="FieldErrors"/> → <c>errors</c>.
/// </summary>
/// <remarks>
/// Never put secrets, tokens or internal reasons here. For example, the login failure
/// is the same for an unknown email, a wrong password and a locked account.
/// </remarks>
public sealed record Error
{
    private static readonly IReadOnlyDictionary<string, string[]> NoFieldErrors =
        new Dictionary<string, string[]>(StringComparer.Ordinal);

    private Error(ErrorKind kind, string title, string detail, IReadOnlyDictionary<string, string[]> fieldErrors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);

        Kind = kind;
        Title = title;
        Detail = detail;
        FieldErrors = fieldErrors;
    }

    public ErrorKind Kind { get; }

    public string Title { get; }

    public string Detail { get; }

    /// <summary>Messages per field name (camelCase, as in the request). Empty when the error isn't about fields.</summary>
    public IReadOnlyDictionary<string, string[]> FieldErrors { get; }

    public static Error Validation(IReadOnlyDictionary<string, string[]> fieldErrors)
    {
        ArgumentNullException.ThrowIfNull(fieldErrors);
        if (fieldErrors.Count == 0)
        {
            throw new ArgumentException("A validation error needs at least one field error.", nameof(fieldErrors));
        }

        return new Error(
            ErrorKind.Validation,
            "One or more validation errors occurred.",
            "Check the highlighted fields and try again.",
            fieldErrors);
    }

    public static Error Conflict(string title, string detail, IReadOnlyDictionary<string, string[]>? fieldErrors = null) =>
        new(ErrorKind.Conflict, title, detail, fieldErrors ?? NoFieldErrors);

    public static Error Unauthorized(string title, string detail) =>
        new(ErrorKind.Unauthorized, title, detail, NoFieldErrors);

    public static Error Forbidden(string title, string detail) =>
        new(ErrorKind.Forbidden, title, detail, NoFieldErrors);
}
