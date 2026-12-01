using FlowPilot.Infrastructure;
using Microsoft.Extensions.Options;

namespace FlowPilot.Api.ClientContext;

public static class ClientContextSetup
{
    public static IServiceCollection AddClientContext(this IServiceCollection services)
    {
        services.AddOptions<ProxyOptions>()
            .BindConfiguration(ProxyOptions.SectionName)
            .ValidateOnStartOutsideDocumentGeneration();
        services.AddSingleton<IValidateOptions<ProxyOptions>, ProxyOptionsValidator>();

        return services;
    }

    /// <summary>After forwarded headers and error handling, before CORS, authentication and rate limiting (§4.9).</summary>
    public static IApplicationBuilder UseClientContext(this IApplicationBuilder app) =>
        app.UseMiddleware<ClientContextMiddleware>();
}
