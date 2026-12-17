using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.Devices;
using RetailFlow.Api.Tenancy;
using RetailFlow.Payments;
using RetailFlow.Payments.Persistence;
using RetailFlow.Platform.Persistence;
using RetailFlow.Returns;
using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.Api.Returns;

/// <summary>A return's refund the acquirer did not confirm at the counter: the customer is still owed it.</summary>
internal sealed record OwedRefundView(
    Guid TransactionId, DateOnly BusinessDate, Guid ReturnId, Guid? StoreId, Guid? SaleId, string Method, decimal Amount, DateTimeOffset RecordedAt);

/// <summary>
/// How the back office concluded it: in its own words, with the refund's TEF reference when
/// there is one. <see cref="OnBehalfOf"/> names the person when the caller is a service
/// account (the Admin today); the caller's own identity is always kept beside it.
/// </summary>
internal sealed record ConcludeRefundRequest(
    string Resolution, string? AcquirerNsu = null, string? TefTransactionId = null, string? AuthorizationCode = null, string? OnBehalfOf = null);

/// <summary>
/// Fase 9: a card or Pix refund the acquirer did not confirm stays owed (refund_failed,
/// ADR-0016) - never silently dropped. The back office sees the list and, once it has
/// refunded the customer some other way (the acquirer's portal, a Pix), records who did it
/// and how. Only then the transaction counts as refunded.
/// </summary>
internal static class OwedRefundEndpoints
{
    public static IEndpointRouteBuilder MapOwedRefundEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin/v1/refunds").RequireAuthorization("AdminOnly");

        admin.MapGet("/owed", async (PaymentsDbContext payments, IReturnRepository returns, RequestContext context, CancellationToken ct) =>
        {
            var tenant = context.Tenant;
            var owed = await payments.Transactions.AsNoTracking()
                .Where(t => t.Tenant == tenant && t.Status == PaymentStatus.RefundFailed && t.ReturnId != null)
                .OrderBy(t => t.CreatedAt)
                .ToListAsync(ct);
            var origins = (await returns.OriginsAsync(tenant, [.. owed.Select(t => t.ReturnId!.Value).Distinct()], ct))
                .ToDictionary(o => o.ReturnId);

            return Results.Ok(owed.Select(t =>
            {
                var origin = origins.GetValueOrDefault(t.ReturnId!.Value);
                return new OwedRefundView(t.Id.Value, t.BusinessDate.Value, t.ReturnId.Value, origin?.StoreId, origin?.SaleId,
                    StoredCodes.PaymentMethods[t.Method], t.Amount.Amount, t.CreatedAt);
            }));
        });

        admin.MapPost("/{transactionId:guid}/conclude", async (
            Guid transactionId, ConcludeRefundRequest body, HttpContext http, PaymentsDbContext payments, RequestContext context,
            TimeProvider time, CancellationToken ct) =>
        {
            if ((body.AcquirerNsu is null) != (body.TefTransactionId is null))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "payments.tef_pair",
                    detail: "The refund's TEF reference needs both the acquirer NSU and the concentrator id, or neither.");
            }

            var tenant = context.Tenant;
            var transaction = await payments.Transactions.FirstOrDefaultAsync(t => t.Tenant == tenant && t.Id == new PaymentTransactionId(transactionId), ct);
            if (transaction is null) return Results.NotFound();

            var tef = body.AcquirerNsu is null ? null : new TefReference(body.AcquirerNsu.Trim(), body.TefTransactionId!.Trim(), body.AuthorizationCode?.Trim());
            var actor = EdgeCaller.ActorOf(http.User);
            var resolvedBy = string.IsNullOrWhiteSpace(body.OnBehalfOf) ? actor : $"{body.OnBehalfOf.Trim()} (via {actor})";
            var concluded = transaction.ConcludeOwedRefund(tef, resolvedBy[..Math.Min(resolvedBy.Length, 120)], body.Resolution ?? string.Empty, time.GetUtcNow());
            if (concluded.IsFailure)
            {
                return Results.Problem(statusCode: concluded.Error.Code == "payments.not_owed" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
                    title: concluded.Error.Code, detail: concluded.Error.Message);
            }

            try
            {
                await payments.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "payments.tef_reference_taken",
                    detail: "That TEF reference is already recorded for another payment.");
            }

            return Results.NoContent();
        });

        return app;
    }
}
