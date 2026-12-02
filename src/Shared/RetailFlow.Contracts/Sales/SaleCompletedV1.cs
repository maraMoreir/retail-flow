namespace RetailFlow.Contracts.Sales;

/// <summary>
/// A sale is final. Published through the outbox in the same transaction as the sale
/// itself (ADR-0003), consumed by projections, the fiscal flow and the ERP connector.
///
/// Primitives only: consumers must not need the Sales assembly to read it, and the
/// shape is a contract - additive changes only; anything else is SaleCompletedV2.
///
/// ExchangeId (added in place, optional): set when the sale is the new half of an exchange,
/// paid in store credit by the return that carries the same id (ADR-0017).
/// </summary>
public sealed record SaleCompletedV1(
    Guid EventId,
    Guid TenantId,
    Guid SaleId,
    Guid StoreId,
    DateOnly BusinessDate,
    string RegisterId,
    long Sequence,
    Guid SessionId,
    string Currency,
    decimal Gross,
    decimal Discount,
    decimal Net,
    DateTimeOffset CompletedAt,
    IReadOnlyList<SaleCompletedV1.Line> Lines,
    IReadOnlyList<SaleCompletedV1.Tender> Tenders,
    Guid? ExchangeId = null) : IIntegrationEvent
{
    public sealed record Line(int Number, string ProductCode, decimal Quantity, decimal UnitPrice, decimal Discount, decimal Net);

    public sealed record Tender(string Method, decimal Amount, string? AcquirerNsu, string? TefTransactionId);
}
