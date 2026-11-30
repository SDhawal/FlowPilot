using FlowPilot.Application.Auth.GetCurrentUser;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        // Plain handler classes, one per use case (no mediator library).
        services.AddScoped<GetCurrentUserHandler>();

        return services;
    }
}
