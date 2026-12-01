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
        services.AddScoped<IRefreshTokenStore, RefreshTokenStore>();
        services.AddSingleton<IAuthEventLog, AuthEventLog>();

        return services;
    }
}
