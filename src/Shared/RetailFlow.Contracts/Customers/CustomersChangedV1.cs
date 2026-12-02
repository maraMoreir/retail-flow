namespace RetailFlow.Contracts.Customers;

/// <summary>
/// The ERP changed customers. Published by the ERP Connector with each customer's internal
/// id from the De-Para; consumed by the cloud's customer replica, which the stores query
/// one customer at a time (ADR-0027). Minimal on purpose - id, CPF, name - and personal
/// data: nobody logs it, and it never travels to the stores in bulk.
/// </summary>
public sealed record CustomersChangedV1(Guid EventId, Guid TenantId, string Source, IReadOnlyList<CustomersChangedV1.Customer> Customers) : IIntegrationEvent
{
    public sealed record Customer(Guid CustomerId, string Code, string Document, string Name);
}
