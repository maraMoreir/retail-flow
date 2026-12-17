using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// The real Api - Wolverine with its Postgres outbox and RabbitMQ transport, every module
/// schema migrated - against disposable containers. Only authentication is replaced: a
/// test scheme that hands out a device token for one store.
/// </summary>
public sealed class SaleApiFixture : IAsyncLifetime
{
    public static readonly Guid StoreId = Guid.CreateVersion7();
    public const string ProbeQueue = "it.sale-events";

    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly PostgreSqlContainer _postgres;
    private readonly IContainer _pgBouncer;
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();

    private WebApplicationFactory<Program> _factory = null!;
    private IConnection _rabbit = null!;

    public IChannel Probe { get; private set; } = null!;

    public SaleApiFixture()
    {
        _postgres = new PostgreSqlBuilder("postgres:16-alpine").WithNetwork(_network).WithNetworkAliases(PostgresAlias).Build();

        // ADR-0011: the Api reaches its data through PgBouncer in transaction pooling, as in
        // production - so a session-state habit (SET, LISTEN, session advisory lock, a
        // prepared statement assumed to stay on one backend) fails here, not under load.
        _pgBouncer = new ContainerBuilder("edoburu/pgbouncer:v1.24.1-p1")
            .WithNetwork(_network)
            .WithEnvironment("DATABASE_URL", $"postgres://postgres:postgres@{PostgresAlias}:5432/postgres")
            .WithEnvironment("POOL_MODE", "transaction")
            .WithEnvironment("AUTH_TYPE", "scram-sha-256")
            // The application role (ADR-0014) is created by the Api at startup; PgBouncer finds its secret through auth_query.
            .WithEnvironment("AUTH_USER", "postgres")
            .WithEnvironment("DEFAULT_POOL_SIZE", "10")
            .WithEnvironment("MAX_CLIENT_CONN", "500")
            .WithEnvironment("MAX_PREPARED_STATEMENTS", "200")
            .WithPortBinding(PgBouncerPort, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(PgBouncerPort))
            .Build();
    }

    private const string PostgresAlias = "postgres";
    private const int PgBouncerPort = 5432;

    /// <summary>Direct to Postgres: for the test's own assertions, and for what needs a session (migrations, the messaging agent).</summary>
    public string PostgresConnectionString => _postgres.GetConnectionString();

    /// <summary>Through PgBouncer, in transaction pooling - what the Api uses for every business read and write.</summary>
    public string PooledConnectionString => new NpgsqlConnectionStringBuilder
    {
        Host = _pgBouncer.Hostname,
        Port = _pgBouncer.GetMappedPublicPort(PgBouncerPort),
        Database = "postgres",
        Username = "postgres",
        Password = "postgres",
        NoResetOnClose = true, // DISCARD ALL means nothing to a pooled server connection (ADR-0011)
        MaxPoolSize = 20,
    }.ConnectionString;

    /// <summary>
    /// Through PgBouncer as the application role (ADR-0014): neither owner nor BYPASSRLS, so every
    /// test in this suite runs under row-level security, the tenant set per transaction.
    /// </summary>
    public string AppConnectionString => new NpgsqlConnectionStringBuilder(PooledConnectionString)
    {
        Username = "retailflow_app",
        Password = "integration-only-app-role",
    }.ConnectionString;

    /// <summary>Keycloak's operator directory, as the tests set it (ADR-0038).</summary>
    public TestOperatorSource Operators { get; } = new();

    /// <summary>The running host's services - to publish on its bus as another container would.</summary>
    public IServiceProvider Services => _factory.Services;

    public async Task InitializeAsync()
    {
        await _network.CreateAsync();
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync(), _redis.StartAsync());
        await _pgBouncer.StartAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", PooledConnectionString);
            builder.UseSetting("ConnectionStrings:" + RetailFlow.Platform.Tenancy.TenantDatabase.AppConnectionName, AppConnectionString);
            // The read path (ADR-0010) on the same database, told apart by its name: never the dev replica of appsettings.Development.
            builder.UseSetting("ConnectionStrings:" + RetailFlow.Platform.Tenancy.TenantDatabase.ReadConnectionName,
                new Npgsql.NpgsqlConnectionStringBuilder(AppConnectionString) { ApplicationName = "rf-read" }.ConnectionString);
            builder.UseSetting("ConnectionStrings:" + RetailFlow.Platform.DependencyInjection.SessionConnectionName, _postgres.GetConnectionString());
            builder.UseSetting("RabbitMq:Uri", _rabbitMq.GetConnectionString());
            builder.UseSetting("Redis:ConnectionString", _redis.GetConnectionString());
            builder.UseSetting("Database:MigrateOnStartup", "true");
            builder.UseSetting("ArchiveExport:Enabled", "false"); // appsettings.Development points it at the dev object storage
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<RetailFlow.Api.Operators.IOperatorSource>(Operators);
                services.AddAuthentication(TestDevice.Name)
                    .AddScheme<AuthenticationSchemeOptions, TestDevice>(TestDevice.Name, _ => { });
                services.PostConfigure<AuthenticationOptions>(o =>
                {
                    o.DefaultAuthenticateScheme = TestDevice.Name;
                    o.DefaultChallengeScheme = TestDevice.Name;
                });
            });
        });

        // Booting the host runs the migrations and lets Wolverine provision the exchange.
        using (var warmUp = _factory.CreateClient())
        {
            await warmUp.GetAsync(new Uri("/health/live", UriKind.Relative));
        }

        _rabbit = await new ConnectionFactory { Uri = new Uri(_rabbitMq.GetConnectionString()) }.CreateConnectionAsync();
        Probe = await _rabbit.CreateChannelAsync();
        await Probe.ExchangeDeclareAsync(RetailFlow.Platform.DependencyInjection.IntegrationEventsExchange, ExchangeType.Fanout, durable: true);
        await Probe.QueueDeclareAsync(ProbeQueue, durable: true, exclusive: false, autoDelete: false);
        await Probe.QueueBindAsync(ProbeQueue, RetailFlow.Platform.DependencyInjection.IntegrationEventsExchange, routingKey: string.Empty);
    }

    /// <summary>A channel of its own on the test's broker connection; a refused declaration closes only it.</summary>
    public Task<IChannel> NewChannelAsync() => _rabbit.CreateChannelAsync();

    public HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestDevice.Name);
        return client;
    }

    /// <summary>Every message the outbox delivered to the integration exchange so far.</summary>
    public async Task<List<string>> DrainEventsAsync(TimeSpan settle)
    {
        await Task.Delay(settle);
        var bodies = new List<string>();
        while (await Probe.BasicGetAsync(ProbeQueue, autoAck: true) is { } message)
        {
            bodies.Add(System.Text.Encoding.UTF8.GetString(message.Body.Span));
        }

        return bodies;
    }

    public async Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task DisposeAsync()
    {
        await Probe.DisposeAsync();
        await _rabbit.DisposeAsync();
        await _factory.DisposeAsync();
        await _pgBouncer.DisposeAsync();
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbitMq.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask());
        await _network.DisposeAsync();
    }

    /// <summary>A device token for <see cref="StoreId"/>, as the gateway would have validated.</summary>
    private sealed class TestDevice(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "TestDevice";

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();

            // A real device token goes to the real device scheme: the fleet tests exercise it.
            if (header.StartsWith("Bearer ", StringComparison.Ordinal)) return await Context.AuthenticateAsync("Device");
            if (!header.StartsWith(Name, StringComparison.Ordinal)) return AuthenticateResult.NoResult();

            var claims = new List<Claim> { new("sub", "edge-device"), new("store_id", StoreId.ToString()) };
            claims.AddRange(Request.Headers["X-Test-Roles"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim(ClaimTypes.Role, r)));
            var identity = new ClaimsIdentity(claims, Name);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name));
        }
    }
}

internal static class HttpExtensions
{
    public static Task<HttpResponseMessage> PostIdempotentAsync(this HttpClient client, string path, object body, Guid key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key.ToString());
        return client.SendAsync(request);
    }
}

/// <summary>Stands in for Keycloak's admin API: whoever the test puts here is in the realm.</summary>
public sealed class TestOperatorSource : RetailFlow.Api.Operators.IOperatorSource
{
    public List<RetailFlow.Api.Operators.OperatorRecord> People { get; } = [];

    public Task<IReadOnlyList<RetailFlow.Api.Operators.OperatorRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RetailFlow.Api.Operators.OperatorRecord>>([.. People]);
}
