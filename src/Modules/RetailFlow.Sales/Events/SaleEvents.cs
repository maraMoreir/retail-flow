using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Sales.Events;

/// <summary>One line as carried on <see cref="SaleCompleted"/>: a payload, not an entity.</summary>
public sealed record SaleLineItem(int LineNumber, string ProductCode, decimal Quantity, decimal UnitPrice, decimal Discount, decimal Net);

public sealed record SalePaymentItem(PaymentMethod Method, decimal Amount, string? AcquirerNsu, string? TefTransactionId);

public sealed record SaleStarted(Guid SaleId, TransactionKey Key, Guid SessionId) : DomainEvent;

/// <summary>
/// The sale is final. What the rest of the chain reacts to: stock movement, fiscal
/// document, the cash session's expected figures, the ERP.
/// </summary>
public sealed record SaleCompleted(
    Guid SaleId,
    TransactionKey Key,
    Guid SessionId,
    Currency Currency,
    decimal Gross,
    decimal Discount,
    decimal Net,
    decimal Change,
    IReadOnlyList<SaleLineItem> Lines,
    IReadOnlyList<SalePaymentItem> Payments) : DomainEvent;

/// <summary>Cancelled while still open: nothing was issued, nothing to compensate fiscally.</summary>
public sealed record SaleCancelled(Guid SaleId, TransactionKey Key, string Reason) : DomainEvent;
