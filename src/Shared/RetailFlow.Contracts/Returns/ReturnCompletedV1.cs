namespace RetailFlow.Contracts.Returns;

/// <summary>
/// A return is final (ADR-0017). Published through the outbox in the same transaction as
/// the return, its stock movements and its refunds. The Fiscal container issues the
/// return NF-e from it; the ERP connector reports it to the client's ERP.
///
/// Primitives only, additive changes only - anything else is ReturnCompletedV2.
/// </summary>
public sealed record ReturnCompletedV1(
    Guid EventId,
    Guid TenantId,
    Guid ReturnId,
    Guid StoreId,
    DateOnly BusinessDate,
    Guid SaleId,
    string SaleKey,
    Guid? ExchangeId,
    string Currency,
    decimal Total,
    DateTimeOffset CompletedAt,
    IReadOnlyList<ReturnCompletedV1.Item> Items,
    IReadOnlyList<ReturnCompletedV1.Refund> Refunds,
    ReturnCompletedV1.ConsumerData? Consumer = null) : IIntegrationEvent
{
    public sealed record Item(int SaleLine, string ProductCode, decimal Quantity, string Reason, bool ToQuarantine, decimal Amount);

    /// <summary>Status "refunded", or "refund_failed" when the acquirer did not confirm - awaiting refund.</summary>
    public sealed record Refund(string Method, decimal Amount, string Status);

    /// <summary>
    /// Who brought the goods back - the counterparty the return NF-e must name. Personal data
    /// (ADR-0027): it travels to the Fiscal container and ends in the fiscal XML, whose legal
    /// retention it then follows. The returns tables do not keep it, and nothing logs it.
    /// Added in place (optional) - events recorded before it have none.
    /// </summary>
    public sealed record ConsumerData(
        string Cpf, string Name, string Street, string Number, string District, int CityCode, string City, string State, string ZipCode);
}
