using RetailFlow.Telemetry;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using RetailFlow.Gateway;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.Gateway")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

builder.AddRetailFlowTelemetry("RetailFlow.Gateway");

// People and back-office systems come with a Keycloak token; Store Edges with the short
// device token the Api issues against a proof of possession (ADR-0026). Both validated
// here, so a forged or revoked-and-expired token never reaches a backend.
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Keycloak:Authority"];
        options.Audience = builder.Configuration["Keycloak:Audience"];
        // HTTPS to the issuer, except in development and where it sits on a private network
        // with the hosts (staging, ADR-0039: Keycloak:RequireHttpsMetadata=false).
        options.RequireHttpsMetadata = builder.Configuration.GetValue("Keycloak:RequireHttpsMetadata", !builder.Environment.IsDevelopment());
    })
    .AddJwtBearer(GatewayPolicies.DeviceScheme, options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
        {
            ValidIssuer = GatewayPolicies.DeviceIssuer,
            ValidAudience = GatewayPolicies.DeviceIssuer,
            IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(
                builder.Configuration["DeviceTokens:SigningKey"] ?? throw new InvalidOperationException("Missing DeviceTokens:SigningKey."))),
            ValidateLifetime = true,
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(GatewayPolicies.Authenticated, policy => policy
        .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, GatewayPolicies.DeviceScheme)
        .RequireAuthenticatedUser())
    // Back-office routes: a person or service account with the Keycloak admin role -
    // never a store device, whatever its token says.
    .AddPolicy(GatewayPolicies.Admin, policy => policy
        .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(context => GatewayPolicies.HasRealmRole(context.User, "admin")));

// Rate limit per store, not per IP: a store is one NAT address with many tills, and one
// misbehaving store (a sync loop after a long outage) must not starve the others.
var limits = builder.Configuration.GetSection(StoreRateLimitOptions.SectionName).Get<StoreRateLimitOptions>() ?? new();
var tenancy = builder.Configuration.GetSection(GatewayTenancy.SectionName).Get<GatewayTenancy>() ?? new();
var tenantLimits = builder.Configuration.GetSection(TenantLimitOptions.SectionName).Get<TenantLimitOptions>() ?? new();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Per tenant first (ADR-0014): a chain's rate and daily quota, whatever the route.
    options.GlobalLimiter = tenantLimits.Limiter();
    options.AddPolicy(GatewayPolicies.PerStore, context => RateLimitPartition.GetTokenBucketLimiter(
        StorePartition.KeyOf(context),
        _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = limits.Burst,
            TokensPerPeriod = limits.PerSecond,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            QueueLimit = 0,
        }));
});

builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

app.UseSerilogRequestLogging();
app.UseAuthentication();
app.UseAuthorization();
app.Use(tenancy.Stamp); // the tenant from the token, as a header the services trust; 403 without one
app.UseRateLimiter();

app.MapGet("/health/live", () => Results.Ok());
app.MapReverseProxy();

app.Run();
