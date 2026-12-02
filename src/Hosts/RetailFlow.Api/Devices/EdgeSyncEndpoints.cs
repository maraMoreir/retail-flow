using System.Text;
using RetailFlow.Api.Cashier;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Returns;
using RetailFlow.Api.Sales;
using RetailFlow.Api.Tenancy;
using RetailFlow.Coordination.Idempotency;

namespace RetailFlow.Api.Devices;

internal sealed record EdgeMessage(long Id, Guid AggregateId, string Type, string Payload, string? TraceParent);

internal sealed record EdgeVerdict(long Id, int Status, string? Detail);

internal sealed record EdgeSyncResponse(IReadOnlyList<EdgeVerdict> Results);

/// <summary>
/// The cloud end of the Store Edge's outbox. A batch is applied in order, each message in
/// its own scope and transaction, through the same recorders as the POS's direct calls -
/// with the aggregate's id as the Idempotency-Key, so a batch resent after a dropped
/// connection replays instead of duplicating.
///
/// Every message gets a verdict. The Edge confirms what was accepted or already there,
/// sets aside what was refused for a business reason, and retries only what got no
/// answer - one bad sale never holds the store's queue hostage.
/// </summary>
internal static class EdgeSyncEndpoints
{
    public const string SaleCompleted = "sale.completed.v1";
    public const string SessionOpened = "cash_session.opened.v1";
    public const string SessionClosed = "cash_session.closed.v1";
    public const string DayClosed = "sales.day_closed.v1";
    public const string ReturnCompleted = "return.completed.v1";
    public const string ExchangeCompleted = "exchange.completed.v1";

    public static IEndpointRouteBuilder MapEdgeSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var edge = app.MapGroup(EdgeContractMiddleware.EdgePrefix + "/v1").RequireAuthorization();

        edge.MapPost("/sync", async (IReadOnlyList<EdgeMessage> batch, HttpContext http, IServiceScopeFactory scopes, DeviceRegistry devices, CancellationToken ct) =>
        {
            if (RequestContext.StoreOf(http.User) is not { } store)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "The token carries no store");
            }

            // A device revoked while its token is still valid stops at its next attempt (ADR-0026).
            if (http.User.FindFirst("typ")?.Value == "device"
                && (!Guid.TryParse(http.User.FindFirst("sub")?.Value, out var deviceId)
                    || await devices.GetAsync(deviceId, ct) is not { Device.Status: DeviceManagement.DeviceStatus.Active }))
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "devices.not_active");
            }

            var verdicts = new List<EdgeVerdict>(batch.Count);
            foreach (var message in batch.OrderBy(m => m.Id))
            {
                await using var scope = scopes.CreateAsyncScope();
                var key = IdempotencyKey.From(message.AggregateId);
                var body = Encoding.UTF8.GetBytes(message.Payload);

                ApiOutcome outcome = message.Type switch
                {
                    SaleCompleted => await scope.ServiceProvider.GetRequiredService<SaleRecorder>()
                        .RecordAsync(store, IdempotentRequest.For(key, SaleEndpoints.Endpoint, body), ct),
                    SessionOpened => await scope.ServiceProvider.GetRequiredService<CashSessionOpener>()
                        .OpenAsync(store, IdempotentRequest.For(key, CashSessionEndpoints.OpenEndpoint, body), ct),
                    SessionClosed => await scope.ServiceProvider.GetRequiredService<CashSessionCloser>()
                        .CloseAsync(store, IdempotentRequest.For(key, CashSessionCloser.Endpoint, body), ct),
                    DayClosed => await scope.ServiceProvider.GetRequiredService<DayAuditor>()
                        .AuditAsync(store, IdempotentRequest.For(key, DayAuditor.Endpoint, body), ct),
                    ReturnCompleted => await scope.ServiceProvider.GetRequiredService<ReturnRecorder>()
                        .RecordAsync(store, IdempotentRequest.For(key, ReturnEndpoints.Endpoint, body), fromStoreEdge: true, ct),
                    ExchangeCompleted => await scope.ServiceProvider.GetRequiredService<ExchangeRecorder>()
                        .RecordAsync(store, IdempotentRequest.For(key, ExchangeEndpoints.Endpoint, body), fromStoreEdge: true, ct),
                    _ => ApiOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "edge.unknown_message", message.Type),
                };

                verdicts.Add(new EdgeVerdict(message.Id, outcome.Status, outcome.Code));
            }

            RetailFlow.Telemetry.BusinessMetrics.EdgeSynced(store.Value, DateTimeOffset.UtcNow, verdicts.Select(v => v.Status));
            return Results.Ok(new EdgeSyncResponse(verdicts));
        });

        // Catalog and price deltas for the store's replica, fed by the ERP Connector's events.
        edge.MapGet("/catalog", Catalog.CatalogFeedEndpoint.GetAsync);

        return app;
    }
}
