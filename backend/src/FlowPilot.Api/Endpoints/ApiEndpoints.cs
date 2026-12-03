using FlowPilot.Api.Diagnostics;
using FlowPilot.Api.Endpoints.Auth;

namespace FlowPilot.Api.Endpoints;

public static class ApiEndpoints
{
    public const string Prefix = "/api";

    /// <summary>
    /// Secure by default: every endpoint under <c>/api</c> requires a valid session. Anonymous endpoints opt out
    /// one by one with <c>AllowAnonymous()</c> on the endpoint, never on a group (an <c>[AllowAnonymous]</c>
    /// anywhere in an endpoint's metadata skips authorization, so a group-level one would silently open
    /// everything in it). An integration test fails if any <c>/api</c> endpoint lacks the requirement.
    /// </summary>
    public static IEndpointRouteBuilder MapApiEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Prefix).RequireAuthorization();

        api.MapMeEndpoints();
        api.MapAuthEndpoints();

        // TEMPORARY: removed in the client-IP fix PR. Inherits the group's authorization requirement.
        api.MapForwardingDiagnostics();

        return app;
    }
}
