using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Cashier.Events;

public sealed record CashSessionOpenedEvent(
    CashSessionId SessionId, StoreId Store, RegisterId Register, Guid OperatorId,
    BusinessDate BusinessDate, Money OpeningFloat) : DomainEvent;

public sealed record CashMovementRecordedEvent(CashSessionId SessionId, CashMovement Movement) : DomainEvent;

public sealed record CashSessionClosedEvent(
    CashSessionId SessionId, IReadOnlyList<ClosingCount> Counts, bool AutoClosed, string? Justification) : DomainEvent;

public sealed record CashSessionReconciledEvent(CashSessionId SessionId, Guid ReconciledBy) : DomainEvent;
