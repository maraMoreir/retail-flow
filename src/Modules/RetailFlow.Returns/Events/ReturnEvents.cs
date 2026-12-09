using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Returns.Events;

public sealed record ReturnedItem(int SaleLine, string ProductCode, decimal Quantity, ReturnReason Reason, bool ToQuarantine, decimal Refund);

public sealed record RefundItem(int PaymentIndex, PaymentMethod Method, decimal Amount, string? AcquirerNsu, string? TefTransactionId);

/// <summary>
/// The return is final. What follows from it: stock back (sellable or quarantine), the
/// refund on each original tender, the fiscal return document and the ERP.
/// </summary>
public sealed record ReturnCompleted(
    Guid ReturnId,
    Guid SaleId,
    TransactionKey SaleKey,
    Guid? ExchangeId,
    Currency Currency,
    decimal Total,
    IReadOnlyList<ReturnedItem> Items,
    IReadOnlyList<RefundItem> Refunds) : DomainEvent;
