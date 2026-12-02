using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Cashier;
using RetailFlow.Payments;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;

namespace RetailFlow.Sales.Persistence;

/// <summary>
/// Maps the aggregate to rows and back. The row model is explicit because the aggregate's
/// value objects (UnitPrice with ten decimals, Quantity, Money per line) do not map
/// cleanly to columns, and bending the domain to fit EF would be the wrong trade.
/// </summary>
internal sealed class SaleRepository(SalesDbContext db) : ISaleRepository
{
    private static readonly Dictionary<SaleStatus, string> Statuses = new()
    {
        [SaleStatus.Open] = "open",
        [SaleStatus.Completed] = "completed",
        [SaleStatus.Cancelled] = "cancelled",
    };

    public async Task AddAsync(Sale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        await db.Sales.AddAsync(ToRow(sale), cancellationToken);
    }

    public async Task<Sale?> GetByIdAsync(SaleId id, CancellationToken cancellationToken = default)
    {
        var row = await db.Sales.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id.Value, cancellationToken);
        return row is null ? null : ToSale(row);
    }

    public async Task<Sale?> GetByKeyAsync(TransactionKey key, CancellationToken cancellationToken = default)
    {
        var row = await db.Sales.AsNoTracking().SingleOrDefaultAsync(s =>
            s.TenantId == key.Tenant.Value && s.StoreId == key.Store.Value && s.BusinessDate == key.BusinessDate.Value &&
            s.RegisterId == key.Register.Value && s.TranSeq == key.Sequence, cancellationToken);
        return row is null ? null : ToSale(row);
    }

    private static SaleRow ToRow(Sale sale) => new()
    {
        TenantId = sale.Tenant.Value,
        Id = sale.Id.Value,
        BusinessDate = sale.BusinessDate.Value,
        StoreId = sale.Store.Value,
        RegisterId = sale.Register.Value,
        TranSeq = sale.Sequence,
        SessionId = sale.Session.Value,
        OperatorId = sale.OperatorId,
        Status = Statuses[sale.Status],
        Currency = sale.Currency.ToString(),
        GrossAmount = sale.Gross.Amount,
        DiscountAmount = (sale.LineDiscounts + sale.SaleDiscount).Amount,
        SaleDiscount = sale.SaleDiscount.Amount,
        NetAmount = sale.Total.Amount,
        ChangeAmount = sale.Change.Amount,
        StartedAt = sale.StartedAt,
        CompletedAt = sale.CompletedAt,
        CancelledAt = sale.CancelledAt,
        CancellationReason = sale.CancellationReason,
        ExchangeId = sale.ExchangeId,
        Tenders = JsonSerializer.Serialize(sale.Payments.Select(p => new TenderJson(
            StoredCodes.PaymentMethods[p.Method], p.Amount.Amount,
            p.Tef?.AcquirerNsu, p.Tef?.ConcentratorTransactionId, p.Tef?.AuthorizationCode))),
        Lines = [.. sale.Lines.Select(l => new SaleLineRow
        {
            TenantId = sale.Tenant.Value,
            Id = Guid.CreateVersion7(),
            BusinessDate = sale.BusinessDate.Value,
            SaleId = sale.Id.Value,
            LineNumber = l.Number,
            ProductCode = l.Product.Value,
            Quantity = l.Quantity.Value,
            UnitPrice = l.UnitPrice.Value,
            LineDiscount = l.LineDiscount.Amount,
            AllocatedDiscount = l.AllocatedDiscount.Amount,
            NetAmount = l.Net.Amount,
            Cancelled = l.Cancelled,
            CancellationReason = l.CancellationReason,
            PricingContext = l.Pricing is null ? null : JsonSerializer.Serialize(l.Pricing),
        })],
    };

    private static Sale ToSale(SaleRow row)
    {
        var currency = Enum.Parse<Currency>(row.Currency);
        var tenders = JsonSerializer.Deserialize<List<TenderJson>>(row.Tenders) ?? [];
        return Sale.Restore(new SaleSnapshot(
            SaleId.From(row.Id),
            TenantId.From(row.TenantId),
            StoreId.From(row.StoreId),
            RegisterId.From(row.RegisterId),
            BusinessDate.From(row.BusinessDate),
            row.TranSeq,
            CashSessionId.From(row.SessionId),
            row.OperatorId,
            currency,
            StoredCodes.Parse(Statuses, row.Status),
            row.StartedAt,
            row.CompletedAt,
            row.CancelledAt,
            row.CancellationReason,
            row.SaleDiscount,
            [.. row.Lines.Select(l => new SaleLineSnapshot(
                l.LineNumber, l.ProductCode, l.Quantity, l.UnitPrice, l.LineDiscount, l.AllocatedDiscount, l.Cancelled, l.CancellationReason,
                l.PricingContext is null ? null : JsonSerializer.Deserialize<PricingContext>(l.PricingContext)))],
            [.. tenders.Select(t => new SalePayment(
                StoredCodes.Parse(StoredCodes.PaymentMethods, t.Method),
                new Money(t.Amount, currency),
                t.Nsu is null || t.TefId is null ? null : new TefReference(t.Nsu, t.TefId, t.Auth)))],
            row.ExchangeId));
    }

    private sealed record TenderJson(string Method, decimal Amount, string? Nsu, string? TefId, string? Auth);
}
