using FlowPilot.Api.Auth;
using FlowPilot.Api.RateLimiting;
using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.Login;
using FlowPilot.Application.Auth.Logout;
using FlowPilot.Application.Auth.Refresh;
using FlowPilot.Application.Auth.Register;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace FlowPilot.Api.Endpoints.Auth;

/// <summary>
/// <c>/api/auth/*</c> (docs/features/auth.md §4.3–4.7). The group inherits the <c>/api</c> authorization
/// requirement; each anonymous endpoint opts out on its own with <c>AllowAnonymous()</c>.
/// </summary>
public static partial class AuthEndpoints
{
    /// <summary>Auth bodies are tiny; a 4 KB cap stops anyone making us parse (or hash) megabytes.</summary>
    public const long MaxBodyBytes = 4 * 1024;

    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Auth");

        auth.MapPost("/register", RegisterAsync)
            .AllowAnonymous()
            .WithName("Register")
            .RequireRateLimiting(AuthRateLimiting.Register)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        auth.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .WithName("Login")
            .RequireRateLimiting(AuthRateLimiting.Login)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // Anonymous: the refresh token is the credential, so this works after the access token has expired.
        // Shares the "auth-session" bucket with logout.
        auth.MapPost("/refresh", RefreshAsync)
            .AllowAnonymous()
            .WithName("RefreshSession")
            .RequireRateLimiting(AuthRateLimiting.Session)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // Anonymous: the refresh token identifies the session, so it works with an expired access token.
        auth.MapPost("/logout", LogoutAsync)
            .AllowAnonymous()
            .WithName("Logout")
            .RequireRateLimiting(AuthRateLimiting.Session)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // NOT anonymous: inherits the /api requirement, so it needs a valid access token. The cookie isn't the
        // credential here, so a forged cross-site request can't trigger it; the CSRF checks still run because
        // in web mode it clears the cookie. No rate limit: authenticated, and cheap.
        auth.MapPost("/logout-all", LogoutAllAsync)
            .WithName("LogoutAll")
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return api;
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> LogoutAsync(
        HttpContext context,
        AuthTransport transport,
        LogoutHandler handler,
        CancellationToken cancellationToken,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RefreshTokenRequest? request = null)
    {
        var mode = transport.Resolve(context);
        if (mode.IsFailure)
        {
            return mode.Error.ToProblem();
        }

        var token = transport.ReadRefreshToken(context, mode.Value, request?.RefreshToken);
        var result = await handler.HandleAsync(new LogoutCommand(token, FromBody: mode.Value == TransportMode.Native), cancellationToken);
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        transport.ClearRefreshToken(context, mode.Value);
        return TypedResults.NoContent();
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> LogoutAllAsync(
        HttpContext context,
        AuthTransport transport,
        LogoutAllHandler handler,
        CancellationToken cancellationToken)
    {
        var mode = transport.Resolve(context);
        if (mode.IsFailure)
        {
            return mode.Error.ToProblem();
        }

        var result = await handler.HandleAsync(cancellationToken);
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        transport.ClearRefreshToken(context, mode.Value);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<AuthResponse>, ProblemHttpResult>> RefreshAsync(
        HttpContext context,
        AuthTransport transport,
        RefreshSessionHandler handler,
        CancellationToken cancellationToken,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RefreshTokenRequest? request = null)
    {
        var mode = transport.Resolve(context);
        if (mode.IsFailure)
        {
            return mode.Error.ToProblem();
        }

        var token = transport.ReadRefreshToken(context, mode.Value, request?.RefreshToken);
        var command = new RefreshSessionCommand(token, FromBody: mode.Value == TransportMode.Native);
        var result = await handler.HandleAsync(command, cancellationToken);
        if (result.IsFailure)
        {
            if (result.Error.Kind == Application.Common.ErrorKind.Unauthorized)
            {
                // The browser's cookie is dead whatever the cause; remove it so it isn't sent again.
                transport.ClearRefreshToken(context, mode.Value);
            }

            return result.Error.ToProblem();
        }

        var session = result.Value;
        var refreshForBody = transport.DeliverRefreshToken(context, mode.Value, session.RefreshToken, session.RefreshTokenExpiresAt);
        return TypedResults.Ok(AuthResponse.From(session, refreshForBody));
    }

    private static async Task<Results<Ok<AuthResponse>, ProblemHttpResult>> LoginAsync(
        LoginRequest request,
        HttpContext context,
        AuthTransport transport,
        LoginHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var mode = transport.Resolve(context);
        if (mode.IsFailure)
        {
            return mode.Error.ToProblem();
        }

        // Web: the session this browser already has (if any) gets replaced. Native never sends cookies.
        var previous = transport.ReadRefreshToken(context, mode.Value, bodyToken: null);
        var command = new LoginCommand((request.Email ?? string.Empty).Trim(), request.Password ?? string.Empty, previous);
        var result = await handler.HandleAsync(command, cancellationToken);
        if (result.IsFailure)
        {
            if (result.Error == AuthErrors.InvalidCredentials)
            {
                LogLoginFailed(loggerFactory.CreateLogger(typeof(AuthEndpoints))); // no email: that's personal data
            }

            return result.Error.ToProblem();
        }

        var session = result.Value;
        var refreshForBody = transport.DeliverRefreshToken(context, mode.Value, session.RefreshToken, session.RefreshTokenExpiresAt);
        return TypedResults.Ok(AuthResponse.From(session, refreshForBody));
    }

    private static async Task<Results<Created<AuthResponse>, ProblemHttpResult>> RegisterAsync(
        RegisterRequest request,
        HttpContext context,
        AuthTransport transport,
        RegisterHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // Web or native, and the CSRF checks, before anything is created.
        var mode = transport.Resolve(context);
        if (mode.IsFailure)
        {
            return mode.Error.ToProblem();
        }

        // JSON with a missing field binds as null; treat it as empty so the validator reports it.
        var command = new RegisterCommand((request.Email ?? string.Empty).Trim(), request.Password ?? string.Empty);
        var result = await handler.HandleAsync(command, cancellationToken);
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        var session = result.Value;
        LogUserRegistered(loggerFactory.CreateLogger(typeof(AuthEndpoints)), session.User.Id);

        var refreshForBody = transport.DeliverRefreshToken(context, mode.Value, session.RefreshToken, session.RefreshTokenExpiresAt);
        return TypedResults.Created("/api/me", AuthResponse.From(session, refreshForBody));
    }

    [LoggerMessage(EventName = "UserRegistered", Level = LogLevel.Information, Message = "User {UserId} registered")]
    private static partial void LogUserRegistered(ILogger logger, Guid userId);

    [LoggerMessage(EventName = "LoginFailed", Level = LogLevel.Information, Message = "Sign-in failed")]
    private static partial void LogLoginFailed(ILogger logger);
}
