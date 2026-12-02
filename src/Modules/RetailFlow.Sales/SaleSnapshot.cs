using RetailFlow.Cashier;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Sales;

/// <summary>A stored sale, as handed back by persistence to <see cref="Sale.Restore"/>.</summary>
public sealed record SaleSnapshot(
    SaleId Id,
    TenantId Tenant,
    StoreId Store,
    RegisterId Register,
    BusinessDate BusinessDate,
    long Sequence,
    CashSessionId Session,
    Guid OperatorId,
    Currency Currency,
    SaleStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? CancelledAt,
    string? CancellationReason,
    decimal SaleDiscount,
    IReadOnlyList<SaleLineSnapshot> Lines,
    IReadOnlyList<SalePayment> Payments,
    Guid? ExchangeId = null);

public sealed record SaleLineSnapshot(
    int Number,
    string Product,
    decimal Quantity,
    decimal UnitPrice,
    decimal LineDiscount,
    decimal AllocatedDiscount,
    bool Cancelled,
    string? CancellationReason,
    RetailFlow.StoreCatalog.Pricing.PricingContext? Pricing = null);

/// <summary>Port for storing sales. Lookups by the natural key are how a duplicate is caught.</summary>
public interface ISaleRepository
{
    Task AddAsync(Sale sale, CancellationToken cancellationToken = default);

    Task<Sale?> GetByIdAsync(SaleId id, CancellationToken cancellationToken = default);

    Task<Sale?> GetByKeyAsync(TransactionKey key, CancellationToken cancellationToken = default);
}
