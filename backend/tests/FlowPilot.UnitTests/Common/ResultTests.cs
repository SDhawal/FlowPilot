using FlowPilot.Application.Common;

namespace FlowPilot.UnitTests.Common;

public sealed class ResultTests
{
    private static readonly Error SampleError = Error.Unauthorized("Session expired", "Your session has expired. Sign in again.");

    [Fact]
    public void Success_exposes_the_value()
    {
        var result = Result<int>.Success(42);

        result.IsSuccess.ShouldBeTrue();
        result.IsFailure.ShouldBeFalse();
        result.Value.ShouldBe(42);
    }

    [Fact]
    public void Failure_exposes_the_error()
    {
        var result = Result<int>.Failure(SampleError);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBeSameAs(SampleError);
    }

    [Fact]
    public void Reading_the_value_of_a_failure_throws()
    {
        var result = Result<string>.Failure(SampleError);

        Should.Throw<InvalidOperationException>(() => result.Value);
    }

    [Fact]
    public void Reading_the_error_of_a_success_throws()
    {
        var result = Result<string>.Success("ok");

        Should.Throw<InvalidOperationException>(() => result.Error);
    }

    [Fact]
    public void Implicit_conversions_build_success_and_failure()
    {
        Result<string> success = "ok";
        Result<string> failure = SampleError;

        success.Value.ShouldBe("ok");
        failure.Error.ShouldBeSameAs(SampleError);
    }

    [Fact]
    public void Success_rejects_null()
    {
        Should.Throw<ArgumentNullException>(() => Result<string>.Success(null!));
    }

    [Fact]
    public void Match_calls_only_the_branch_for_the_outcome()
    {
        Result<int>.Success(2).Match(v => $"value {v}", e => e.Title).ShouldBe("value 2");
        Result<int>.Failure(SampleError).Match(v => $"value {v}", e => e.Title).ShouldBe("Session expired");
    }
}
