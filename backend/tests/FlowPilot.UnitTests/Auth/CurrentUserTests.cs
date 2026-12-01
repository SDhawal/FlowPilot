using System.Security.Claims;
using FlowPilot.Api.Auth;
using FlowPilot.Api.Endpoints;
using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.GetCurrentUser;
using FlowPilot.Application.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FlowPilot.UnitTests.Auth;

public sealed class HttpCurrentUserTests
{
    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly Guid SessionId = Guid.CreateVersion7();

    [Fact]
    public void Reads_user_and_session_from_an_authenticated_principal()
    {
        var current = Create(new Claim("sub", UserId.ToString()), new Claim("sid", SessionId.ToString()));

        current.UserId.ShouldBe(UserId);
        current.RequiredUserId.ShouldBe(UserId);
        current.SessionId.ShouldBe(SessionId);
    }

    [Fact]
    public void Anonymous_request_has_no_user_and_RequiredUserId_throws()
    {
        var current = Create(authenticated: false, claims: new Claim("sub", UserId.ToString()));

        current.UserId.ShouldBeNull();
        current.SessionId.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => current.RequiredUserId);
    }

    [Fact]
    public void Malformed_subject_is_treated_as_no_user()
    {
        Create(new Claim("sub", "not-a-guid")).UserId.ShouldBeNull();
    }

    private static HttpCurrentUser Create(params Claim[] claims) => Create(authenticated: true, claims);

    private static HttpCurrentUser Create(bool authenticated, params Claim[] claims)
    {
        var identity = authenticated ? new ClaimsIdentity(claims, "Bearer") : new ClaimsIdentity(claims);
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        return new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
    }
}

public sealed class GetCurrentUserHandlerTests
{
    private static readonly UserSummary Ada = new(Guid.CreateVersion7(), "ada@example.com", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Returns_the_signed_in_users_summary()
    {
        var handler = new GetCurrentUserHandler(new FixedUser(Ada.Id), new FakeIdentity(Ada));

        var result = await handler.HandleAsync(CancellationToken.None);

        result.Value.ShouldBe(Ada);
    }

    [Fact]
    public async Task A_user_deleted_after_the_session_check_is_a_session_expired_401()
    {
        var handler = new GetCurrentUserHandler(new FixedUser(Ada.Id), new FakeIdentity(user: null));

        var result = await handler.HandleAsync(CancellationToken.None);

        result.Error.ShouldBeSameAs(AuthErrors.SessionExpired);
    }

    private sealed class FixedUser(Guid id) : ICurrentUser
    {
        public Guid? UserId => id;

        public Guid RequiredUserId => id;

        public Guid? SessionId => null;
    }

    private sealed class FakeIdentity(UserSummary? user) : IIdentityService
    {
        public Task<UserSummary?> FindByIdAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(user?.Id == userId ? user : null);

        public Task<Result<AuthUser>> CreateUserAsync(string email, string password, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AuthUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ValidatePasswordAsync(string email, string password, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> RotateSecurityStampAsync(Guid userId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}

public sealed class ResultHttpExtensionsTests
{
    [Theory]
    [InlineData(ErrorKind.Conflict, 409)]
    [InlineData(ErrorKind.Unauthorized, 401)]
    [InlineData(ErrorKind.Forbidden, 403)]
    public void Maps_each_error_kind_to_one_status(ErrorKind kind, int status)
    {
        var error = kind switch
        {
            ErrorKind.Conflict => Error.Conflict("T", "D."),
            ErrorKind.Unauthorized => Error.Unauthorized("T", "D."),
            _ => Error.Forbidden("T", "D."),
        };

        var problem = error.ToProblem().ProblemDetails;

        problem.Status.ShouldBe(status);
        problem.Title.ShouldBe("T");
        problem.Detail.ShouldBe("D.");
    }

    [Fact]
    public void Validation_and_conflict_carry_field_errors()
    {
        var validation = Error.Validation(new Dictionary<string, string[]> { ["email"] = ["Email is required."] }).ToProblem();
        var conflict = AuthErrors.EmailAlreadyRegistered.ToProblem();

        validation.StatusCode.ShouldBe(400);
        validation.ProblemDetails.ShouldBeOfType<HttpValidationProblemDetails>().Errors["email"].ShouldBe(["Email is required."]);
        conflict.ProblemDetails.ShouldBeOfType<HttpValidationProblemDetails>().Errors.ShouldContainKey("email");
    }

    [Fact]
    public void Errors_without_fields_are_plain_problem_details()
    {
        AuthErrors.SessionExpired.ToProblem().ProblemDetails.ShouldBeOfType<ProblemDetails>();
    }
}
