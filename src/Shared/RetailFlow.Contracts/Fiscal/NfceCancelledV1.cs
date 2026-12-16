namespace RetailFlow.Contracts.Fiscal;

/// <summary>
/// The NFC-e of a sale was cancelled at SEFAZ, from the back office (ADR-0006). Cancelling the
/// fiscal document does not undo the sale: the stock, the cash and the ERP still count it until
/// a return brings it back (ADR-0016, step 5). Published through the outbox in the same
/// transaction as the cancellation; the Api keeps the sale on the back office's list until it
/// is returned or someone concludes it.
///
/// Primitives only, additive changes only - anything else is NfceCancelledV2.
/// </summary>
public sealed record NfceCancelledV1(
    Guid EventId,
    Guid TenantId,
    Guid StoreId,
    Guid SaleId,
    DateOnly BusinessDate,
    string AccessKey,
    DateTimeOffset CancelledAt,
    string CancelledBy,
    string Reason) : IIntegrationEvent;
