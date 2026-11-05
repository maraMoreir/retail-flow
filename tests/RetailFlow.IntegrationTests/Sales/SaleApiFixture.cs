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

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();

    private WebApplicationFactory<Program> _factory = null!;
    private IConnection _rabbit = null!;

    public IChannel Probe { get; private set; } = null!;

    public string PostgresConnectionString => _postgres.GetConnectionString();

    /// <summary>The running host's services - to publish on its bus as another container would.</summary>
    public IServiceProvider Services => _factory.Services;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync(), _redis.StartAsync());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            builder.UseSetting("RabbitMq:Uri", _rabbitMq.GetConnectionString());
            builder.UseSetting("Redis:ConnectionString", _redis.GetConnectionString());
            builder.UseSetting("Database:MigrateOnStartup", "true");
            builder.ConfigureTestServices(services =>
            {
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
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbitMq.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask());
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
