using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RetailFlow.ChaosTests.Network;

/// <summary>
/// The cloud end, as a real HTTP server on a real port: what the Edge's sync and customer
/// lookup talk to, through a <see cref="ChaosProxy"/>. It records what it received, so a
/// test can tell "the request never arrived" from "it arrived and the answer was lost".
/// </summary>
public sealed class FakeCloud : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeCloud(WebApplication app) => _app = app;

    /// <summary>Every (outbox id, aggregate id) the cloud was sent, in arrival order, one entry per batch.</summary>
    public ConcurrentQueue<IReadOnlyList<(long Id, Guid AggregateId)>> Batches { get; } = new();

    public ConcurrentDictionary<string, object> Customers { get; } = new();

    /// <summary>Answer 200 with a body that stops mid-JSON: a broken gateway, a bug, a proxy rewriting the stream.</summary>
    public bool AnswerWithTruncatedJson { get; set; }

    public IPEndPoint EndPoint { get; private set; } = null!;

    public static async Task<FakeCloud> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var cloud = new FakeCloud(app);

        app.MapPost("/" + RetailFlow.StoreEdge.Sync.CloudSyncWorker.SyncPath, async (HttpContext http) =>
        {
            using var batch = await JsonDocument.ParseAsync(http.Request.Body);
            var received = batch.RootElement.EnumerateArray()
                .Select(m => (m.GetProperty("id").GetInt64(), m.GetProperty("aggregateId").GetGuid())).ToList();
            cloud.Batches.Enqueue(received);

            if (cloud.AnswerWithTruncatedJson)
            {
                return Results.Text("{\"results\":[{\"id\":" + received[0].Item1 + ",\"stat", "application/json");
            }

            return Results.Json(new { results = received.Select(r => new { id = r.Item1, status = 201, detail = (string?)null }) });
        });

        app.MapPost("/" + RetailFlow.StoreEdge.Sync.CloudCustomerLookup.Path, async (HttpContext http) =>
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body);
            return cloud.Customers.TryGetValue(body.RootElement.GetProperty("document").GetString()!, out var card)
                ? Results.Json(card)
                : Results.NotFound();
        });

        app.MapFallback(() => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        cloud.EndPoint = new IPEndPoint(IPAddress.Loopback, address.Port);
        return cloud;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
