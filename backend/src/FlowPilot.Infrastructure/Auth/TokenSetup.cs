using FlowPilot.Application.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>Registers token options (validated at startup) and the access-token issuer.</summary>
public static class TokenSetup
{
    public static IServiceCollection AddTokenIssuing(this IServiceCollection services)
    {
        // Bound from the final IConfiguration in DI, so test factories can override values.
        services.AddOptions<JwtOptions>()
            .BindConfiguration(JwtOptions.SectionName)
            .ValidateOnStartOutsideDocumentGeneration();
        services.AddSingleton<IPostConfigureOptions<JwtOptions>, DevelopmentSigningKey>();
        services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();

        services.AddOptions<RefreshTokenOptions>()
            .BindConfiguration(RefreshTokenOptions.SectionName)
            .ValidateOnStartOutsideDocumentGeneration();
        services.AddSingleton<IValidateOptions<RefreshTokenOptions>, RefreshTokenOptionsValidator>();
        // Application handlers take the plain class, so Application doesn't depend on the options package.
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<RefreshTokenOptions>>().Value);

        services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();
        services.AddScoped<ISessionValidator, SessionValidator>();
        // One store instance per scope serves both roles.
        services.AddScoped<RefreshTokenStore>();
        services.AddScoped<IRefreshTokenStore>(sp => sp.GetRequiredService<RefreshTokenStore>());
        services.AddScoped<IExpiredRefreshTokenDeleter>(sp => sp.GetRequiredService<RefreshTokenStore>());
        services.AddSingleton<IAuthEventLog, AuthEventLog>();

        // Expired-row cleanup (§4.15): a scoped sweeper, run by a background loop.
        services.AddScoped(sp => new RefreshTokenSweeper(
            sp.GetRequiredService<IExpiredRefreshTokenDeleter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RefreshTokenSweeper>>()));
        services.AddHostedService<RefreshTokenCleanupService>();

        return services;
    }
}
