using RetailFlow.Telemetry;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Cashier;
using RetailFlow.Api.Devices;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.HealthChecks;
using RetailFlow.Api.Middleware;
using RetailFlow.Api.Sales;
using RetailFlow.Api.Persistence;
using RetailFlow.Api.Tenancy;
using RetailFlow.Payments.Persistence;
using RetailFlow.Sales.Persistence;
using RetailFlow.Customers.Persistence;
using RetailFlow.Returns.Persistence;
using RetailFlow.StockLedger.Persistence;
using RetailFlow.StoreCatalog.Persistence;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Contracts;
using RetailFlow.DeviceManagement.Contracts;
using RetailFlow.Platform;
using RetailFlow.Platform.Persistence;
using RetailFlow.Platform.Tenancy;
using Serilog;

// Two-stage Serilog init: a minimal bootstrap logger captures anything that goes
// wrong before configuration/DI are even up, then gets replaced by the fully
// configured one below.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithThreadId()
        .Enrich.WithProperty("Application", "RetailFlow.Api")
        .Enrich.WithProperty("Environment", context.HostingEnvironment.EnvironmentName)
        .WriteTo.Console()
        .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

    builder.AddRetailFlowTelemetry("RetailFlow.Api");

    builder.AddRetailFlowInfrastructure(
        typeof(RetailFlow.Sales.Sale).Assembly,
        typeof(RetailFlow.StockLedger.StockMovement).Assembly,
        typeof(RetailFlow.Contracts.Notification.NotificationChannel).Assembly,
        typeof(RetailFlow.Api.Catalog.CatalogChangedHandler).Assembly);

    // The Api hosts sales, returns, cash, payments, the catalog and customer replicas and devices (C4).
    // One DbContext and schema per module (ADR-0001); a sale joins them in one transaction.
    // The contexts connect as the application role when one is configured, so row-level
    // security binds them, and scope every transaction to the request's tenant (ADR-0014).
    var postgres = builder.Configuration.GetConnectionString(RetailFlow.Platform.Tenancy.TenantDatabase.AppConnectionName) is { Length: > 0 } appConnection
        ? appConnection
        : builder.Configuration.GetConnectionString("Postgres")!;
    builder.Services
        .AddCashierPersistence(postgres)
        .AddSalesPersistence(postgres)
        .AddPaymentsPersistence(postgres)
        .AddStockLedgerPersistence(postgres)
        .AddStoreCatalogPersistence(postgres)
        .AddReturnsPersistence(postgres)
        .AddCustomersPersistence(postgres, builder.Configuration["Customers:FingerprintKey"]
            ?? throw new InvalidOperationException("Missing required configuration: Customers:FingerprintKey."));
    builder.Services
        .ScopeToTenant<RetailFlow.Cashier.Persistence.CashierDbContext>()
        .ScopeToTenant<RetailFlow.Sales.Persistence.SalesDbContext>()
        .ScopeToTenant<RetailFlow.Payments.Persistence.PaymentsDbContext>()
        .ScopeToTenant<RetailFlow.StockLedger.Persistence.StockLedgerDbContext>()
        .ScopeToTenant<RetailFlow.StoreCatalog.Persistence.StoreCatalogDbContext>()
        .ScopeToTenant<RetailFlow.Returns.Persistence.ReturnsDbContext>()
        .ScopeToTenant<RetailFlow.Customers.Persistence.CustomersDbContext>();
    builder.Services.AddScoped<RequestContext>();
    builder.Services.AddSingleton<DeviceDataSource>();
    builder.Services.AddSingleton<DeviceRegistry>();
    builder.Services.AddSingleton<RetailFlow.Api.Stores.StoreDirectory>();
    builder.Services.AddSingleton<RetailFlow.Api.Stores.NetworkHealth>();
    builder.Services.AddSingleton<RetailFlow.Api.Devices.OwedReversals>();
    builder.Services.AddSingleton<RetailFlow.Api.Sales.CancelledReceipts>();
    var directory = builder.Configuration.GetSection("Keycloak").Get<RetailFlow.Api.Operators.OperatorDirectorySettings>() ?? new RetailFlow.Api.Operators.OperatorDirectorySettings();
    builder.Services.AddSingleton(directory);
    builder.Services.AddHttpClient(RetailFlow.Api.Operators.KeycloakOperatorSource.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
    builder.Services.AddSingleton<RetailFlow.Api.Operators.IOperatorSource, RetailFlow.Api.Operators.KeycloakOperatorSource>();
    builder.Services.AddSingleton<RetailFlow.Api.Operators.OperatorPins>();
    builder.Services.AddScoped<SaleRecorder>();
    builder.Services.AddScoped<RetailFlow.Api.Returns.ReturnRecorder>();
    builder.Services.AddScoped<RetailFlow.Api.Returns.ExchangeRecorder>();
    builder.Services.AddSingleton(builder.Configuration.GetSection("Returns").Get<RetailFlow.Api.Returns.ReturnOptions>() ?? new RetailFlow.Api.Returns.ReturnOptions());
    builder.Services.AddScoped<CashSessionOpener>();
    builder.Services.AddScoped<CashSessionCloser>();
    builder.Services.AddScoped<RetailFlow.Api.Sales.DayAuditor>();

    builder.Services.AddSingleton(new ContractWindow(
        builder.Configuration.GetValue("EdgeContract:Minimum", 1),
        builder.Configuration.GetValue("EdgeContract:Current", 1)).Validate());

    builder.Services.AddOpenApi();

    var keycloakAuthority = builder.Configuration["Keycloak:Authority"]
        ?? throw new InvalidOperationException("Missing required configuration: Keycloak:Authority.");
    var keycloakAudience = builder.Configuration["Keycloak:Audience"]
        ?? throw new InvalidOperationException("Missing required configuration: Keycloak:Audience.");

    // Two kinds of caller: people and back-office systems with a Keycloak token, Store
    // Edges with a short-lived device token (ADR-0026). A policy scheme reads the token's
    // issuer and forwards to the scheme that can validate it.
    builder.Services.AddSingleton<DeviceTokens>();
    var deviceKey = new DeviceTokens(builder.Configuration, TimeProvider.System).Key;
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme = "KeycloakOrDevice";
            options.DefaultChallengeScheme = "KeycloakOrDevice";
        })
        .AddPolicyScheme("KeycloakOrDevice", "Keycloak or device token", options =>
        {
            options.ForwardDefaultSelector = context =>
            {
                var header = context.Request.Headers.Authorization.ToString();
                if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return JwtBearerDefaults.AuthenticationScheme;
                var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
                var raw = header["Bearer ".Length..].Trim();
                return handler.CanReadToken(raw) && handler.ReadJsonWebToken(raw).Issuer == DeviceTokens.Issuer
                    ? DeviceTokens.Scheme
                    : JwtBearerDefaults.AuthenticationScheme;
            };
        })
        .AddJwtBearer(DeviceTokens.Scheme, options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = DeviceTokens.Issuer,
                ValidAudience = DeviceTokens.Issuer,
                IssuerSigningKey = deviceKey,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
            };
        })
        .AddJwtBearer(options =>
        {
            options.Authority = keycloakAuthority;
            options.Audience = keycloakAudience;
            // Keycloak in dev mode serves its realm over plain HTTP - fine locally,
            // never in a real environment (see docs/SECURITY.md once written).
            // HTTPS to the issuer, except in development and where it sits on a private network
            // with the hosts (staging, ADR-0039: Keycloak:RequireHttpsMetadata=false).
            options.RequireHttpsMetadata = builder.Configuration.GetValue("Keycloak:RequireHttpsMetadata", !builder.Environment.IsDevelopment());
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
            };
        });

    builder.Services.AddTransient<IClaimsTransformation, KeycloakRoleClaimsTransformation>();

    builder.Services.AddAuthorizationBuilder()
        .AddPolicy("Manager", policy => policy.RequireRole("manager", "admin"))
        .AddPolicy("Customer", policy => policy.RequireRole("customer"))
        .AddPolicy("AdminOnly", policy => policy.RequireRole("admin"));

    // ADR-0010: the next months' partitions made ahead, the old ones archived. Here because
    // this host owns the migrations; --migrate runs it once too, so a deploy never leaves
    // the coming month without its partition.
    builder.Services.AddPartitionMaintenance(builder.Configuration);
    RetailFlow.Api.Archive.PartitionExportRegistration.AddPartitionExport(builder.Services, builder.Configuration);

    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();

    var app = builder.Build();

    // In a real environment migrations are a deploy step, run once before the new version
    // starts and never raced by every replica: `--migrate` applies them and exits (ADR-0039).
    // Development and the tests migrate on startup instead.
    var migrateOnly = args.Contains("--migrate");
    if (migrateOnly || app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
    {
        await app.MigrateModuleSchemasAsync();
    }

    await app.Services.GetRequiredService<RetailFlow.Api.Stores.StoreDirectory>().EnsureSchemaAsync();
    await app.Services.GetRequiredService<DeviceRegistry>().EnsureSchemaAsync();
    await app.Services.GetRequiredService<RetailFlow.Api.Stores.NetworkHealth>().EnsureSchemaAsync();
    await app.Services.GetRequiredService<RetailFlow.Api.Devices.OwedReversals>().EnsureSchemaAsync();
    await app.Services.GetRequiredService<RetailFlow.Api.Sales.CancelledReceipts>().EnsureSchemaAsync();
    await app.Services.GetRequiredService<RetailFlow.Api.Operators.OperatorPins>().EnsureSchemaAsync();

    // Row-level security on every tenant table this host owns (ADR-0014). Partitions are
    // reached through their parent, whose policy applies; they get one too, so a direct
    // read of a partition is no way around it.
    await RetailFlow.Platform.Tenancy.TenantIsolation.EnsureAsync(
        app.Services.GetRequiredService<RetailFlow.Platform.Tenancy.TenantDatabase>().System,
        app.Configuration.GetConnectionString(RetailFlow.Platform.Tenancy.TenantDatabase.AppConnectionName),
        RetailFlow.Api.Tenancy.TenantTables.All);

    if (migrateOnly)
    {
        await app.Services.GetRequiredService<RetailFlow.Platform.Persistence.PartitionMaintenance>().RunAsync();
        Log.Information("Database migrated; exiting (--migrate)");
        return;
    }

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
    }

    app.UseExceptionHandler();
    app.UseMiddleware<CorrelationIdMiddleware>();
    app.UseMiddleware<EdgeContractMiddleware>();
    app.UseSerilogRequestLogging();

    app.UseHttpsRedirection();
    app.UseAuthentication();
    app.UseAuthorization();
    app.Use(TenantGate.Run); // the tenant from the token, or 403 - before any endpoint touches the database

    app.MapDeviceEndpoints(builder.Configuration);
    app.MapFleetEndpoints();
    RetailFlow.Api.Stores.StoreEndpoints.MapStoreEndpoints(app);
    app.MapCashSessionEndpoints();
    app.MapSaleEndpoints();
    app.MapDayAuditEndpoints();
    RetailFlow.Api.Returns.ReturnEndpoints.MapReturnEndpoints(app);
    RetailFlow.Api.Returns.OwedRefundEndpoints.MapOwedRefundEndpoints(app);
    app.MapOwedReversalEndpoints();
    RetailFlow.Api.Sales.CancelledReceiptEndpoints.MapCancelledReceiptEndpoints(app);
    RetailFlow.Api.Operators.OperatorEndpoints.MapOperatorEndpoints(app);
    RetailFlow.Api.Returns.ExchangeEndpoints.MapExchangeEndpoints(app);
    app.MapEdgeSyncEndpoints();
    RetailFlow.Api.Catalog.CatalogAdminEndpoints.MapCatalogAdminEndpoints(app);
    RetailFlow.Api.Customers.CustomerEndpoints.MapCustomerEndpoints(app);

    // /health/live: is the process itself up - no dependency checks, always cheap.
    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = _ => false,
        ResponseWriter = HealthCheckResponseWriter.WriteAsync,
    });

    // /health/ready: can this instance actually serve traffic right now.
    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready"),
        ResponseWriter = HealthCheckResponseWriter.WriteAsync,
    });

    // /health: everything registered, for local/manual debugging.
    app.MapHealthChecks("/health", new HealthCheckOptions
    {
        ResponseWriter = HealthCheckResponseWriter.WriteAsync,
    });

    app.Run();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    // HostAbortedException is thrown by `dotnet ef` design-time tooling (and by
    // WebApplicationFactory in tests) spinning the host up just far enough to
    // inspect it - not a real startup failure, so it's excluded here and left to
    // propagate normally. Everything else: log with full detail, THEN rethrow -
    // swallowing it would make the process exit 0 on a failed startup, which
    // breaks orchestrator health/restart logic and silently leaves
    // WebApplicationFactory with no host to test against.
    Log.Fatal(ex, "RetailFlow.Api terminated unexpectedly during startup");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

// Top-level statements generate an `internal` Program class by default; this partial
// declaration makes it public so RetailFlow.IntegrationTests can boot the whole app
// via WebApplicationFactory<Program>.
public partial class Program;
