using System.Text.Json;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Tenancy;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Platform.Persistence;
using RetailFlow.Sales.Audit;
using RetailFlow.Sales.Persistence;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Sales;

internal sealed record ManifestSale(Guid SaleId, decimal Total);

/// <summary>What the store sold on a business day that is over: every completed sale, with its total.</summary>
internal sealed record DayManifestRequest(DateOnly BusinessDate, IReadOnlyList<ManifestSale> Sales);

internal sealed record DayFindingResponse(string Kind, Guid SaleId, decimal? StoreTotal, decimal? CloudTotal);

internal sealed record DayAuditResponse(
    Guid StoreId, DateOnly BusinessDate, string Status, int StoreCount, decimal StoreTotal, int CloudCount, decimal CloudTotal,
    IReadOnlyList<DayFindingResponse> Findings, DateTimeOffset AuditedAt)
{
    public static DayAuditResponse Of(DayAudit audit) => new(
        audit.Store.Value, audit.BusinessDate, audit.Status.ToString().ToLowerInvariant(), audit.StoreCount, audit.StoreTotal,
        audit.CloudCount, audit.CloudTotal,
        [.. audit.Findings.Select(f => new DayFindingResponse(KindOf(f.Kind), f.SaleId, f.StoreTotal, f.CloudTotal))], audit.AuditedAt);

    private static string KindOf(DayFindingKind kind) => kind switch
    {
        DayFindingKind.MissingInCloud => "missing_in_cloud",
        DayFindingKind.UnknownToStore => "unknown_to_store",
        _ => "amount_mismatch",
    };
}

internal static class DayAuditEndpoints
{
    public static IEndpointRouteBuilder MapDayAuditEndpoints(this IEndpointRouteBuilder app)
    {
        // Operations, through the gateway: the days to look at, most recent first.
        app.MapGroup("/admin/v1").RequireAuthorization("AdminOnly").MapGet("/day-audits", async (
            DateOnly from, string? status, IDayAuditStore audits, RequestContext context, CancellationToken ct) =>
        {
            if (status is not (null or "" or "matched" or "diverged"))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "status is matched or diverged");
            }

            DayAuditStatus? filter = status switch
            {
                "matched" => DayAuditStatus.Matched,
                "diverged" => DayAuditStatus.Diverged,
                _ => null,
            };
            var found = await audits.ListAsync(context.Tenant, from, filter, ct);
            return Results.Ok(found.Select(DayAuditResponse.Of));
        });
        return app;
    }
}

/// <summary>
/// Audits a store's business day against what the cloud recorded (Fase 7: "batch EOD além
/// do trickle"). The manifest arrives through the store's outbox after every message of
/// that day - the outbox is in order - so whatever is missing here was not late: it was
/// refused, or lost. The verdict is always 201: a divergence is data to act on, not a
/// reason to make the store resend.
/// </summary>
internal sealed class DayAuditor(
    RequestContext context,
    SalesDbContext sales,
    SharedDbContext shared,
    IDayAuditStore audits,
    IIdempotencyStore idempotency,
    TimeProvider time,
    ILogger<DayAuditor> logger)
{
    public const string Endpoint = "SYNC sales.day_closed.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ApiOutcome> AuditAsync(StoreId store, IdempotentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DayManifestRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<DayManifestRequest>(request.Body, Json);
        }
        catch (JsonException ex)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "sales.malformed_manifest", ex.Message);
        }

        if (body?.Sales is null || body.BusinessDate == default)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "sales.malformed_manifest");
        }

        await using var unit = await SharedTransaction.BeginAsync(sales, cancellationToken);
        unit.Join(shared);

        if (await request.BeginAsync(idempotency, context.Tenant, cancellationToken) is { } shortCircuit)
        {
            return shortCircuit;
        }

        var recorded = await audits.CompletedSalesAsync(context.Tenant, store, body.BusinessDate, cancellationToken);
        var audit = DayAudit.Compare(
            context.Tenant, store, body.BusinessDate, [.. body.Sales.Select(s => new AuditedSale(s.SaleId, s.Total))], [.. recorded], time.GetUtcNow());
        await audits.SaveAsync(audit, cancellationToken);

        var responseJson = JsonSerializer.Serialize(DayAuditResponse.Of(audit), Json);
        await request.CompleteAsync(idempotency, context.Tenant, StatusCodes.Status201Created, responseJson, cancellationToken);
        await unit.CommitAsync(cancellationToken);

        if (audit.Status == DayAuditStatus.Diverged) LogDiverged(logger, store.Value, body.BusinessDate, audit.Findings.Count);
        return ApiOutcome.Ok(StatusCodes.Status201Created, responseJson);
    }

    private static void LogDiverged(ILogger logger, Guid store, DateOnly day, int findings) =>
        Diverged(logger, store, day, findings, null);

    private static readonly Action<ILogger, Guid, DateOnly, int, Exception?> Diverged = LoggerMessage.Define<Guid, DateOnly, int>(
        LogLevel.Warning, new EventId(7201, "DayDiverged"), "Store {Store} day {BusinessDate}: {Findings} finding(s) between the store and the cloud");
}
