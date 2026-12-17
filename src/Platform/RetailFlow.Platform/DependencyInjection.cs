using RetailFlow.Platform.Tenancy;
using JasperFx.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Platform.Caching;
using RetailFlow.Platform.Idempotency;
using RetailFlow.Platform.Messaging;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Correlation;
using RetailFlow.SharedKernel.Time;
using StackExchange.Redis;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.FluentValidation;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace RetailFlow.Platform;

/// <summary>
/// Everything infrastructure-related that RetailFlow.Api and RetailFlow.Workers both
/// need is wired here, once, so the two hosts can never drift out of sync: EF Core +
/// Postgres, the Wolverine message bus (RabbitMQ transport, Postgres-backed
/// transactional outbox/inbox, FluentValidation middleware, handler discovery from
/// RetailFlow.Contracts), Redis, and health checks.
/// </summary>
public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    /// <summary>The fanout exchange every integration event is published to.</summary>
    public const string IntegrationEventsExchange = "retailflow.integration-events";

    /// <summary>
    /// A direct, session-pooled connection to Postgres - for what needs session state:
    /// the durable messaging agent and schema migrations. Optional; without it they use
    /// <c>ConnectionStrings:Postgres</c>, as in development without PgBouncer.
    /// </summary>
    public const string SessionConnectionName = "PostgresSession";

    /// <param name="moduleAssemblies">
    /// Assemblies Wolverine should scan for handlers. Platform deliberately does not
    /// reference the modules - per docs/ADRs/ADR-0022, dependencies point from the
    /// composition root inwards, never the other way - so the host passes them in.
    /// </param>
    public static IHostApplicationBuilder AddRetailFlowInfrastructure(
        this IHostApplicationBuilder builder,
        params System.Reflection.Assembly[] moduleAssemblies)
    {
        var configuration = builder.Configuration;
        var services = builder.Services;

        var postgresConnectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Missing required configuration: ConnectionStrings:Postgres.");

        // Business data goes through PgBouncer in transaction pooling (ADR-0011). The durable
        // messaging agent elects its leader with session-level advisory locks, which do not
        // survive transaction pooling, so it takes a direct session connection when one is
        // configured. The envelope itself is still written inside the business transaction,
        // on the business connection - the outbox guarantee does not depend on this one.
        var sessionConnectionString = configuration.GetConnectionString(SessionConnectionName) ?? postgresConnectionString;

        var rabbitMq = configuration.GetSection(RabbitMqOptions.SectionName).Get<RabbitMqOptions>()
            ?? throw new InvalidOperationException($"Missing required configuration section: {RabbitMqOptions.SectionName}.");

        var redis = configuration.GetSection(RedisOptions.SectionName).Get<RedisOptions>()
            ?? throw new InvalidOperationException($"Missing required configuration section: {RedisOptions.SectionName}.");

        services.AddRetailFlowTenancy(configuration); // ADR-0014: the tenant of each call and its connections
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton(TimeProvider.System);

        // The shared schema (idempotency keys). No EF retry strategy here or on any
        // context that joins a SharedTransaction: retrying is the client's job, around
        // the whole unit, with the same Idempotency-Key.
        // On the application role when one is configured, scoped to the request's tenant (ADR-0014).
        var appConnectionString = configuration.GetConnectionString(TenantDatabase.AppConnectionName) is { Length: > 0 } app
            ? app
            : postgresConnectionString;
        services.AddDbContext<SharedDbContext>(db => db.UseNpgsql(appConnectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, SharedDbContext.Schema)));
        services.ScopeToTenant<SharedDbContext>();
        services.AddScoped<IIdempotencyStore, PostgresIdempotencyStore>();
        services.AddSingleton<ICorrelationIdProvider, AmbientCorrelationIdProvider>();

        services.AddSingleton<IConnectionMultiplexer>(
            _ => ConnectionMultiplexer.Connect(redis.ConnectionString));

        builder.UseWolverine(opts =>
        {
            // Handlers live in the module assemblies, which the host supplies. Platform
            // cannot reference them without inverting the dependency graph.
            foreach (var assembly in moduleAssemblies)
            {
                opts.Discovery.IncludeAssembly(assembly);
            }

            // Quorum queues (ADR-0008): replicated by Raft, so a confirmed message survives the
            // loss of a broker node - the dead-letter queue included; only the per-process reply
            // queues stay classic. A broker that already has a classic queue of the same name
            // refuses the redeclaration: move its messages and delete it once (see the ADR).
            var rabbit = opts.UseRabbitMq(new Uri(rabbitMq.Uri)).AutoProvision().UseQuorumQueues();

            // A host that consumes integration events names its own queue; it is bound to
            // the fanout exchange, so each consumer has its own queue, retries and dead
            // letters, and a slow one never holds the others back (ADR-0008).
            var listenQueue = configuration["Messaging:ListenQueue"];
            if (!string.IsNullOrWhiteSpace(listenQueue))
            {
                rabbit.BindExchange(IntegrationEventsExchange, Wolverine.RabbitMQ.ExchangeType.Fanout).ToQueue(listenQueue);
                opts.ListenToRabbitQueue(listenQueue);
            }

            // Transactional outbox/inbox (ADR-0003): an envelope is persisted in Postgres
            // in the SAME transaction as the business change - a module DbContext enrolled
            // in IDbContextOutbox - and published to RabbitMQ only after that commit.
            opts.PersistMessagesWithPostgresql(sessionConnectionString);

            // Without durable sending endpoints the envelope is never persisted, only
            // sent after the flush - which is exactly the dual write the outbox removes.
            opts.Policies.UseDurableOutboxOnAllSendingEndpoints();

            // Integration events (RetailFlow.Contracts) leave through one fanout exchange;
            // each consumer binds its own queue, with its own retry and dead letter.
            opts.Publish(publish =>
            {
                publish.MessagesImplementing<RetailFlow.Contracts.IIntegrationEvent>();
                publish.ToRabbitExchange(IntegrationEventsExchange);
            });

            opts.UseEntityFrameworkCoreTransactions();
            // No AutoApplyTransactions: every write path owns its transaction explicitly
            // (SharedTransaction + IDbContextOutbox for a sale). The automatic policy also
            // broke code generation for handlers that resolve a DbContext ("Frame chain is
            // being re-arranged"), and such a handler drops every message it receives.

            opts.UseFluentValidation();

            // Message-queue resilience: a transient failure in a handler (e.g. a
            // brief Postgres blip) gets 5 attempts with growing backoff before
            // Wolverine gives up and moves the message to its error queue - the
            // "Message queue: 5 retries, exponential backoff" policy from the
            // project plan. Sagas/handlers that need different behavior for a
            // specific exception type can add a more specific OnException<T>()
            // policy - the most specific matching policy wins.
            opts.OnException<Exception>()
                .RetryWithCooldown(
                    100.Milliseconds(),
                    250.Milliseconds(),
                    500.Milliseconds(),
                    1.Seconds(),
                    2.Seconds());

            // WolverineFx.RuntimeCompilation (referenced above) auto-registers here
            // and compiles handler-dispatch code with Roslyn on first use - fine for
            // dev/CI. Once there's a real deployment pipeline, switch to pre-generated
            // static code (`dotnet run -- codegen write` + TypeLoadMode.Static) to
            // drop the Roslyn dependency and startup cost from production; see
            // https://wolverinefx.net/guide/codegen.html.
        });

        // Tagged "ready" so RetailFlow.Api's /health/ready endpoint can require all
        // of them while /health/live stays a cheap "is the process up" check.
        services.AddHealthChecks()
            .AddNpgSql(postgresConnectionString, name: "postgresql", tags: ["ready"])
            .AddRabbitMQ(CreateRabbitMqConnectionAsync(rabbitMq.Uri), name: "rabbitmq", tags: ["ready"])
            .AddRedis(redis.ConnectionString, name: "redis", tags: ["ready"]);

        return builder;
    }

    /// <summary>
    /// A dedicated, lazily-created connection for the health check only - kept
    /// separate from whatever connection Wolverine's RabbitMQ transport manages
    /// internally for actual message traffic.
    /// </summary>
    private static Func<IServiceProvider, Task<IConnection>> CreateRabbitMqConnectionAsync(string uri)
    {
        var lazyConnection = new Lazy<Task<IConnection>>(
            () => new ConnectionFactory { Uri = new Uri(uri) }.CreateConnectionAsync());

        return _ => lazyConnection.Value;
    }
}
