using FlowPilot.Api.Endpoints.Auth;
using FlowPilot.Application.Auth.GetCurrentUser;
using Microsoft.AspNetCore.Http.HttpResults;

namespace FlowPilot.Api.Endpoints;

public static class MeEndpoints
{
    /// <summary>Maps <c>GET /me</c> on the authenticated <c>/api</c> group (inherits its authorization requirement).</summary>
    public static RouteGroupBuilder MapMeEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/me", GetCurrentUserAsync)
            .WithName("GetCurrentUser")
            .WithTags("Me")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        return api;
    }

    private static async Task<Results<Ok<UserResponse>, ProblemHttpResult>> GetCurrentUserAsync(
        GetCurrentUserHandler handler, CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(cancellationToken);

        return result.Match<Results<Ok<UserResponse>, ProblemHttpResult>>(
            user => TypedResults.Ok(UserResponse.From(user)),
            error => error.ToProblem());
    }
}
