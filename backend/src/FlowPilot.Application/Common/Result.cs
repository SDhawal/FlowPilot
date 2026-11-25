using System.Diagnostics.CodeAnalysis;

namespace FlowPilot.Application.Common;

/// <summary>
/// The outcome of a use case: either a value or an <see cref="Common.Error"/>.
/// Handlers return expected failures (bad input, wrong password) as results and
/// keep exceptions for bugs and outages, which become 500s.
/// </summary>
public sealed class Result<T>
{
    private readonly T? _value;
    private readonly Error? _error;

    private Result(T value)
    {
        _value = value;
        IsSuccess = true;
    }

    private Result(Error error)
    {
        _error = error;
    }

    [MemberNotNullWhen(true, nameof(_value))]
    [MemberNotNullWhen(false, nameof(_error))]
    public bool IsSuccess { get; }

    public bool IsFailure => !IsSuccess;

    /// <summary>The value. Throws on a failed result: reading it there is a bug, not a user error.</summary>
    public T Value => IsSuccess
        ? _value
        : throw new InvalidOperationException("Can't read the value of a failed result.");

    /// <summary>The error. Throws on a successful result.</summary>
    public Error Error => !IsSuccess
        ? _error
        : throw new InvalidOperationException("Can't read the error of a successful result.");

    public static Result<T> Success(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new Result<T>(value);
    }

    public static Result<T> Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new Result<T>(error);
    }

    /// <summary>Lets a handler write <c>return value;</c>.</summary>
    public static implicit operator Result<T>(T value) => Success(value);

    /// <summary>Lets a handler write <c>return AuthErrors.SessionExpired;</c>.</summary>
    public static implicit operator Result<T>(Error error) => Failure(error);

    /// <summary>Forces the caller to handle both outcomes, which is how endpoints turn a result into a response.</summary>
    public TOut Match<TOut>(Func<T, TOut> onSuccess, Func<Error, TOut> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);

        return IsSuccess ? onSuccess(_value) : onFailure(_error);
    }
}
