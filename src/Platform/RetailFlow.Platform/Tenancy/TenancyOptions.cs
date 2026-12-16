using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Platform.Tenancy;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "The configuration vocabulary: Tenancy:Mode is Single or Multi.")]
public enum TenancyMode
{
    /// <summary>One chain per deployment: the tenant is configuration, and a token naming another one is refused.</summary>
    Single,

    /// <summary>Several chains in one deployment: the tenant comes from the token's <c>tenant</c> claim, which is required.</summary>
    Multi,
}

/// <summary><c>Tenancy</c> configuration (ADR-0014).</summary>
public sealed class TenancyOptions
{
    public const string SectionName = "Tenancy";

    /// <summary>The claim both token kinds carry: Keycloak (a user attribute) and the device token the Api issues.</summary>
    public const string Claim = "tenant";

    public TenancyMode Mode { get; init; } = TenancyMode.Single;

    /// <summary>The chain of a single-tenant deployment. Ignored in <see cref="TenancyMode.Multi"/>.</summary>
    public Guid? TenantId { get; init; }

    /// <summary>
    /// The tenant of a request: in single mode the configured one (a token naming another is
    /// refused - null); in multi mode the token's claim (none - null). Null means no tenant:
    /// the caller answers 403 and nothing reaches the database.
    /// </summary>
    public TenantId? Resolve(ClaimsPrincipal? user)
    {
        var claimed = Guid.TryParse(user?.FindFirst(Claim)?.Value, out var t) && t != Guid.Empty ? t : (Guid?)null;
        if (Mode == TenancyMode.Multi) return claimed is { } c ? RetailFlow.SharedKernel.Identity.TenantId.From(c) : null;

        var configured = TenantId ?? throw new InvalidOperationException("Tenancy:Mode is Single but Tenancy:TenantId is missing.");
        return claimed is null || claimed == configured ? RetailFlow.SharedKernel.Identity.TenantId.From(configured) : null;
    }

    /// <summary>The configured tenant, for work that has no caller (startup seeding in single mode).</summary>
    public TenantId? Configured => TenantId is { } t && t != Guid.Empty ? RetailFlow.SharedKernel.Identity.TenantId.From(t) : null;
}

public static class TenancyRegistration
{
    /// <summary>
    /// <see cref="TenancyOptions"/> and <see cref="TenantDatabase"/> from configuration
    /// (<c>Tenancy</c>, <c>ConnectionStrings:Postgres</c> as owner, <c>ConnectionStrings:PostgresApp</c>
    /// as the restricted application role).
    /// </summary>
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddRetailFlowTenancy(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var options = configuration.GetSection(TenancyOptions.SectionName).Get<TenancyOptions>() ?? new TenancyOptions();
        // Validated where a tenant is resolved, not here: hosts that never resolve one need no Tenancy section.
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, options);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, _ => new TenantDatabase(
            configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("Missing required configuration: ConnectionStrings:Postgres."),
            configuration.GetConnectionString(TenantDatabase.AppConnectionName),
            configuration.GetConnectionString(TenantDatabase.ReadConnectionName)));
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<TenantScope>(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<TenantTransactionInterceptor>(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<TenantCommandInterceptor>(services);
        return services;
    }

    /// <summary>
    /// Puts <typeparamref name="TContext"/> on the application connection, its transactions and
    /// statements scoped to the request's tenant (ADR-0014). Register the context first.
    /// </summary>
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection ScopeToTenant<TContext>(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services)
        where TContext : Microsoft.EntityFrameworkCore.DbContext =>
        Microsoft.Extensions.DependencyInjection.EntityFrameworkServiceCollectionExtensions.ConfigureDbContext<TContext>(services, (sp, options) =>
        {
            options.AddInterceptors(
                Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<TenantTransactionInterceptor>(sp),
                Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<TenantCommandInterceptor>(sp),
                new TenantSaveChangesInterceptor());
        });
}
