using RetailFlow.Telemetry;
using RetailFlow.Admin;
using RetailFlow.Admin.Components;
using RetailFlow.Admin.Gateway;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.Admin")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

builder.AddRetailFlowTelemetry("RetailFlow.Admin");

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// A Keycloak login with the admin role in front of every page (AdminLogin).
var login = builder.AddAdminLogin();

// Everything the Admin shows comes through the gateway, never from a module's database,
// under its own Keycloak service account (client credentials, admin realm role).
var admin = builder.Configuration.GetSection("Admin").Get<AdminSettings>() ?? new AdminSettings();
builder.Services.AddSingleton(admin);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(ServiceAccountTokenHandler.KeycloakClient, client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddTransient<ServiceAccountTokenHandler>();
builder.Services.AddHttpClient<GatewayClient>(client =>
{
    client.BaseAddress = admin.GatewayUrl;
    client.Timeout = TimeSpan.FromSeconds(15);
}).AddHttpMessageHandler<ServiceAccountTokenHandler>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets().AllowAnonymous();
app.MapGet("/health/live", () => Results.Ok()).AllowAnonymous();
app.MapAdminLogin(login);
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
