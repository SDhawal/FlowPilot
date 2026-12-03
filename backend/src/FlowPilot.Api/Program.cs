using FlowPilot.Api.Auth;
using FlowPilot.Api.ClientContext;
using FlowPilot.Api.Diagnostics;
using FlowPilot.Api.OpenApi;
using FlowPilot.Api.RateLimiting;
using FlowPilot.Api.Endpoints;
using FlowPilot.Application;
using FlowPilot.Infrastructure;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole();
}

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddClientContext();
builder.Services.AddJwtAuthentication();
builder.Services.AddAuthRateLimiting();
builder.Services.AddProblemDetails();

// Numbers are numbers. The web defaults also accept "900" for 900, and the OpenAPI generator then documents
// every integer as "integer or string", so the generated client would have to handle strings we never send.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
builder.Services.AddOpenApi(options => options.AddBearerSecurity());

// Render terminates TLS at its proxy and forwards plain HTTP. Its proxy IPs aren't published,
// so we trust whoever is directly connected: safe only because the container is reachable
// through that proxy alone. ForwardLimit stays 1: only the right-most X-Forwarded-For entry
// (appended by the proxy) is used, so a client-supplied entry to its left is ignored.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// "https://*.<project>.pages.dev" entries match Cloudflare Pages preview subdomains. Only our
// Pages project can publish under that suffix; never configure a bare "*.pages.dev".
// Origins are read from the final IConfiguration in DI (not builder.Configuration), so
// configuration added by hosts and test factories after this line is honoured.
builder.Services.AddCors();
builder.Services.AddOptions<CorsOptions>().Configure<IConfiguration>((options, configuration) =>
    options.AddPolicy("web", policy =>
    {
        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                .SetIsOriginAllowedToAllowWildcardSubdomains()
                .AllowAnyHeader()
                .AllowAnyMethod();
        }
    }));

var app = builder.Build();

// TEMPORARY (client-IP diagnostics): record the forwarding headers before UseForwardedHeaders rewrites them.
app.UseRawForwardingCapture();

// First in the pipeline, so everything after it sees the client's scheme and IP.
// Off in Development: nothing sits in front of Kestrel locally, and trusting the headers
// there would let any local tool spoof them.
if (!app.Environment.IsDevelopment())
{
    app.UseForwardedHeaders();
}

app.UseExceptionHandler();
app.UseStatusCodePages();
// Decides whether the request came through our web proxy and fixes the client IP for everything after it.
app.UseClientContext();
app.UseCors("web");
app.UseAuthentication();
app.UseAuthorization();
// After the client context (the bucket key) and authorization (so anonymous junk on protected routes is a cheap 401).
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapHealthEndpoints();
app.MapApiEndpoints();

app.Run();

// Exposed for WebApplicationFactory in integration tests.
public partial class Program;
