using FlowPilot.Application.Auth;
using FlowPilot.Application.Auth.GetCurrentUser;
using FlowPilot.Application.Auth.Login;
using FlowPilot.Application.Auth.Logout;
using FlowPilot.Application.Auth.Refresh;
using FlowPilot.Application.Auth.Register;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        // Plain handler classes, one per use case (no mediator library).
        services.AddScoped<SessionIssuer>();
        services.AddScoped<GetCurrentUserHandler>();
        services.AddScoped<RegisterHandler>();
        services.AddScoped<LoginHandler>();
        services.AddScoped<RefreshSessionHandler>();
        services.AddScoped<LogoutHandler>();
        services.AddScoped<LogoutAllHandler>();

        // Validators are registered by hand (FluentValidation's DI package isn't a dependency). Stateless: singletons.
        services.AddSingleton<IValidator<RegisterCommand>, RegisterValidator>();
        services.AddSingleton<IValidator<LoginCommand>, LoginValidator>();
        services.AddSingleton<IValidator<RefreshSessionCommand>, RefreshTokenRequestValidator>();

        return services;
    }
}
