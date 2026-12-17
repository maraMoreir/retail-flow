using RetailFlow.Api.Devices;
using RetailFlow.Api.Tenancy;
using RetailFlow.Contracts.Fiscal;
using RetailFlow.Platform.Tenancy;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Sales;

/// <summary>A sale whose NFC-e was cancelled and that still counts in the stock, the cash and the ERP.</summary>
public sealed record CancelledReceiptView(
    Guid SaleId, Guid StoreId, DateOnly BusinessDate, string AccessKey, DateTimeOffset CancelledAt, string CancelledBy, string Reason,
    bool SaleArrived, decimal Sold, decimal Returned);

/// <summary>How the back office concluded it without a return - a new NFC-e issued for the same goods, say.</summary>
internal sealed record ConcludeCancelledReceiptRequest(string Resolution, string? OnBehalfOf = null);

/// <summary>
/// ADR-0016, step 5. After the NFC-e (the point of no return) the sale is never reverted by a
/// machine: its compensation is a return (ADR-0017), which brings the stock back, refunds the
/// customer and tells the ERP. Cancelling the NFC-e at SEFAZ does none of that, so the sale
/// stays on this list until what was sold has been returned, or someone concludes it by hand
/// and says why.
/// </summary>
public sealed class CancelledReceipts(TenantDatabase db)
{
    public const string Schema = """
        create table if not exists sales.cancelled_receipts (
            tenant_id     uuid not null,
            access_key    varchar(44) not null,
            sale_id       uuid not null,
            store_id      uuid not null,
            business_date date not null,
            cancelled_at  timestamptz not null,
            cancelled_by  varchar(120) not null,
            reason        varchar(255) not null,
            concluded_by  varchar(120),
            conclusion    varchar(500),
            concluded_at  timestamptz,
            primary key (tenant_id, access_key)
        );
        create index if not exists cancelled_receipts_open_ix on sales.cancelled_receipts (tenant_id) where concluded_at is null;
        """;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var command = db.System.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Idempotent: the same event twice is one row.</summary>
    public async Task RecordAsync(NfceCancelledV1 cancelled, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cancelled);
        await using var command = db.For(TenantId.From(cancelled.TenantId)).CreateCommand("""
            insert into sales.cancelled_receipts (tenant_id, access_key, sale_id, store_id, business_date, cancelled_at, cancelled_by, reason)
            values ($1, $2, $3, $4, $5, $6, $7, $8)
            on conflict (tenant_id, access_key) do nothing
            """);
        command.Parameters.AddWithValue(cancelled.TenantId);
        command.Parameters.AddWithValue(cancelled.AccessKey);
        command.Parameters.AddWithValue(cancelled.SaleId);
        command.Parameters.AddWithValue(cancelled.StoreId);
        command.Parameters.AddWithValue(cancelled.BusinessDate);
        command.Parameters.AddWithValue(cancelled.CancelledAt.ToUniversalTime());
        command.Parameters.AddWithValue(Trim(cancelled.CancelledBy, 120));
        command.Parameters.AddWithValue(Trim(cancelled.Reason, 255));
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The open ones: not concluded, and the sale not fully returned yet. A sale that has not
    /// reached the cloud (the store offline) is open too - nothing has been returned from it.
    /// </summary>
    public async Task<IReadOnlyList<CancelledReceiptView>> OpenAsync(TenantId tenant, CancellationToken ct = default)
    {
        await using var command = db.For(tenant).CreateCommand("""
            select c.sale_id, c.store_id, c.business_date, c.access_key, c.cancelled_at, c.cancelled_by, c.reason,
                   exists (select 1 from sales.sales s where s.tenant_id = c.tenant_id and s.id = c.sale_id) as arrived,
                   coalesce((select sum(i.quantity) from sales.sale_items i
                             where i.tenant_id = c.tenant_id and i.sale_id = c.sale_id and not i.cancelled), 0) as sold,
                   coalesce((select sum(ri.quantity) from returns.returns r
                             join returns.return_items ri on ri.tenant_id = r.tenant_id and ri.return_id = r.id and ri.business_date = r.business_date
                             where r.tenant_id = c.tenant_id and r.sale_id = c.sale_id and r.status = 'completed'), 0) as returned
            from sales.cancelled_receipts c
            where c.tenant_id = $1 and c.concluded_at is null
            order by c.cancelled_at
            """);
        command.Parameters.AddWithValue(tenant.Value);
        var open = new List<CancelledReceiptView>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var view = new CancelledReceiptView(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateOnly>(2), r.GetString(3),
                r.GetFieldValue<DateTimeOffset>(4), r.GetString(5), r.GetString(6), r.GetBoolean(7), r.GetDecimal(8), r.GetDecimal(9));
            if (!view.SaleArrived || view.Returned < view.Sold) open.Add(view);
        }

        return open;
    }

    /// <summary>Concluded by hand. False when there is no such open one.</summary>
    public async Task<bool> ConcludeAsync(TenantId tenant, string accessKey, string by, string conclusion, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var command = db.For(tenant).CreateCommand("""
            update sales.cancelled_receipts set concluded_by = $3, conclusion = $4, concluded_at = $5
            where tenant_id = $1 and access_key = $2 and concluded_at is null
            """);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(accessKey);
        command.Parameters.AddWithValue(Trim(by, 120));
        command.Parameters.AddWithValue(Trim(conclusion, 500));
        command.Parameters.AddWithValue(at);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>Wolverine handler: the Fiscal container cancelled a sale's NFC-e.</summary>
public static class NfceCancelledHandler
{
    public static Task Handle(NfceCancelledV1 cancelled, CancelledReceipts receipts, CancellationToken cancellationToken) =>
        receipts.RecordAsync(cancelled, cancellationToken);
}

internal static class CancelledReceiptEndpoints
{
    public static IEndpointRouteBuilder MapCancelledReceiptEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin/v1/sales/cancelled-receipts").RequireAuthorization("AdminOnly");

        admin.MapGet("/", async (CancelledReceipts receipts, RequestContext context, CancellationToken ct) =>
            Results.Ok(await receipts.OpenAsync(context.Tenant, ct)));

        admin.MapPost("/{accessKey}/conclude", async (
            string accessKey, ConcludeCancelledReceiptRequest body, HttpContext http, CancelledReceipts receipts, RequestContext context,
            TimeProvider time, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Resolution))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "sales.resolution_required",
                    detail: "Say why this sale needs no return (a new NFC-e issued for the same goods, ...).");
            }

            var actor = EdgeCaller.ActorOf(http.User);
            var by = string.IsNullOrWhiteSpace(body.OnBehalfOf) ? actor : $"{body.OnBehalfOf.Trim()} (via {actor})";
            return await receipts.ConcludeAsync(context.Tenant, accessKey, by, body.Resolution.Trim(), time.GetUtcNow(), ct)
                ? Results.NoContent()
                : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "sales.not_pending", detail: "That cancelled NFC-e was already concluded.");
        });

        return app;
    }
}
