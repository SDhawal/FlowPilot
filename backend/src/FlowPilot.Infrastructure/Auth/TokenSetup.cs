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
        var jwt = services.AddOptions<JwtOptions>().BindConfiguration(JwtOptions.SectionName);
        services.AddSingleton<IPostConfigureOptions<JwtOptions>, DevelopmentSigningKey>();
        services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();

        var refresh = services.AddOptions<RefreshTokenOptions>().BindConfiguration(RefreshTokenOptions.SectionName);
        services.AddSingleton<IValidateOptions<RefreshTokenOptions>, RefreshTokenOptionsValidator>();
        // Application handlers take the plain class, so Application doesn't depend on the options package.
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<RefreshTokenOptions>>().Value);

        // Fail fast at startup in every real run. The build-time OpenAPI generator also starts the host,
        // but has no secrets (locally or in CI) and never issues a token, so validation waits for first use there.
        if (!BuildTimeDocumentGeneration.IsActive)
        {
            jwt.ValidateOnStart();
            refresh.ValidateOnStart();
        }

        services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();

        return services;
    }
}
