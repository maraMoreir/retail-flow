using RetailFlow.SharedKernel;

namespace RetailFlow.Sales.Events;

/// <summary>Raised the moment a sale is opened - before any items are added or paid for.</summary>
public sealed record SaleCreatedEvent(Guid SaleId, Guid CustomerId) : DomainEvent;
