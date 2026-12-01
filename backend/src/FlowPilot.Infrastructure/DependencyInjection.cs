using FlowPilot.Infrastructure.Auth;
using FlowPilot.Infrastructure.Identity;
using FlowPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.Infrastructure;

public static class DependencyInjection
{
    public const string ReadyTag = "ready";

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        // The connection string is resolved lazily (when the DbContext is first created), so the host can start
        // without a database or secrets, e.g. during build-time OpenAPI generation.
        services.AddDbContext<AppDbContext>((sp, options) =>
        {
            var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("Default");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "ConnectionStrings:Default is not configured. Set it via user-secrets or the ConnectionStrings__Default environment variable.");
            }

            options.UseNpgsql(connectionString);
        });

        services.AddIdentityStore();
        services.AddTokenIssuing();

        // The default test (CanConnectAsync) swallows the exception, which leaves an unexplained "Unhealthy" in the
        // logs. Opening the connection lets the exception propagate: the health check service logs it (Npgsql
        // messages name the cause, e.g. "28P01: password authentication failed", never the password), while the
        // HTTP response stays a bare "Unhealthy".
        services.AddHealthChecks().AddDbContextCheck<AppDbContext>(
            tags: [ReadyTag],
            customTestQuery: async (context, cancellationToken) =>
            {
                await context.Database.OpenConnectionAsync(cancellationToken);
                await context.Database.CloseConnectionAsync();
                return true;
            });

        return services;
    }
}
