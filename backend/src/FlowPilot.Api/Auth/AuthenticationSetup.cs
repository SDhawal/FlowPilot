using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;
using FlowPilot.Infrastructure;
using FlowPilot.Infrastructure.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace FlowPilot.Api.Auth;

/// <summary>Bearer-token authentication with the per-request session check (docs/features/auth.md §4.9).</summary>
public static class AuthenticationSetup
{
    public static IServiceCollection AddJwtAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

        // Configured lazily from validated JwtOptions: the key is read on the first authenticated request,
        // never while the build-time OpenAPI generator runs.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((bearer, jwt) =>
            {
                bearer.TokenValidationParameters = JwtValidation.CreateParameters(jwt.Value);
                bearer.MapInboundClaims = false; // keep "sub", "sid", "sst" as issued
                bearer.IncludeErrorDetails = false; // never say *why* a token was rejected
                bearer.Events = new JwtBearerEvents
                {
                    OnTokenValidated = CheckSessionAsync,
                    // IncludeErrorDetails = false also drops error="invalid_token". Put just that back, so a client
                    // can tell "no token sent" (plain Bearer) from "token rejected" without learning the reason.
                    OnChallenge = context =>
                    {
                        if (context.AuthenticateFailure is not null)
                        {
                            context.Error = "invalid_token";
                        }

                        return Task.CompletedTask;
                    },
                };
            });

        services.AddAuthorization();
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUser, HttpCurrentUser>();

        // Web refresh cookie and the web/native transport decision (§4.1, §4.11).
        services.AddOptions<AuthCookieOptions>()
            .BindConfiguration(AuthCookieOptions.SectionName)
            .ValidateOnStartOutsideDocumentGeneration();
        services.AddSingleton<IValidateOptions<AuthCookieOptions>, AuthCookieOptionsValidator>();
        services.AddSingleton<RefreshCookie>();
        services.AddSingleton<AuthTransport>();

        return services;
    }

    /// <summary>
    /// A valid signature isn't enough: the user must still exist, the token's stamp hash must be current and the
    /// session must be active. Database errors aren't caught: the request fails with a 500 (no access), and the
    /// client doesn't sign out on a 5xx.
    /// </summary>
    private static async Task CheckSessionAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var userId = principal?.UserId();
        var sessionId = principal?.SessionIdOf();
        var stamp = principal?.FindFirst(AuthClaims.Stamp)?.Value;

        if (userId is null || sessionId is null || string.IsNullOrEmpty(stamp))
        {
            context.Fail("Token is missing a required claim.");
            return;
        }

        var validator = context.HttpContext.RequestServices.GetRequiredService<ISessionValidator>();
        if (!await validator.IsCurrentAsync(userId.Value, sessionId.Value, stamp, context.HttpContext.RequestAborted))
        {
            context.Fail("Session is no longer valid.");
        }
    }
}
