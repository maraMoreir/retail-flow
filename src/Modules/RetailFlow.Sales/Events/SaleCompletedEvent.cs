using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Sales.Events;

/// <summary>
/// Raised once payment is confirmed and the sale is final. This is what the
/// CreateSale saga (see docs/ADRs/001-saga-pattern-for-transactions.md) uses to
/// kick off inventory reservation, fiscal document generation, and customer
/// notification - and what RetailFlow.Platform projects into read-model KPIs.
/// </summary>
public sealed record SaleCompletedEvent(
    Guid SaleId,
    Money TotalAmount,
    IReadOnlyList<SaleLineItem> Items) : DomainEvent;
