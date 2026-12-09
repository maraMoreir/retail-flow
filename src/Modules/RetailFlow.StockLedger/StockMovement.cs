using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.StockLedger;

public enum MovementKind
{
    Sale,
    Purchase,
    Adjustment,
    TransferIn,
    TransferOut,
    Return,
    Loss,
}

public enum StockLocation
{
    SalesFloor,

    /// <summary>Returned with a defect: counted, but not sellable (ADR-0017).</summary>
    Quarantine,

    Transit,
}

/// <summary>
/// One line of the stock ledger (ADR-0007). Append-only: there is no balance column to
/// update, so a hot SKU on Black Friday is a stream of INSERTs instead of a queue for
/// one row's lock - and the history that explains every divergence survives.
///
/// Quantity is signed: negative leaves stock. A correction is a new movement in the
/// other direction, never an edit of this one, which is why every property is init-only.
/// </summary>
public sealed record StockMovement
{
    public Guid Id { get; init; }

    public TenantId Tenant { get; init; }

    public BusinessDate BusinessDate { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    public StoreId Store { get; init; }

    public ProductCode Product { get; init; } = null!;

    public StockLocation Location { get; init; }

    public MovementKind Kind { get; init; }

    public decimal Quantity { get; init; }

    /// <summary>The sale, return or receipt that caused it.</summary>
    public Guid ReferenceId { get; init; }

    public string? Reason { get; init; }

    /// <summary>Stock leaving the sales floor because it was sold.</summary>
    public static StockMovement ForSale(
        TenantId tenant, StoreId store, BusinessDate businessDate, Guid saleId, ProductCode product, Quantity quantity, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        Tenant = tenant,
        Store = store,
        BusinessDate = businessDate,
        OccurredAt = at,
        Product = product ?? throw new ArgumentNullException(nameof(product)),
        Location = StockLocation.SalesFloor,
        Kind = MovementKind.Sale,
        Quantity = -quantity.Value,
        ReferenceId = saleId,
    };

    /// <summary>
    /// Stock coming back. A defective item goes to quarantine, not to the sellable
    /// balance (ADR-0017).
    /// </summary>
    public static StockMovement ForReturn(
        TenantId tenant, StoreId store, BusinessDate businessDate, Guid returnId, ProductCode product, Quantity quantity,
        bool defective, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        Tenant = tenant,
        Store = store,
        BusinessDate = businessDate,
        OccurredAt = at,
        Product = product ?? throw new ArgumentNullException(nameof(product)),
        Location = defective ? StockLocation.Quarantine : StockLocation.SalesFloor,
        Kind = MovementKind.Return,
        Quantity = quantity.Value,
        ReferenceId = returnId,
        Reason = defective ? "defective" : null,
    };

    /// <summary>The balance is the sum of the movements - nothing else is stored.</summary>
    public static decimal Balance(IEnumerable<StockMovement> movements, StockLocation location = StockLocation.SalesFloor) =>
        movements.Where(m => m.Location == location).Sum(m => m.Quantity);
}
