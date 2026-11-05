using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.StoreEdge.Sales;

/// <summary>
/// C4 "Sale Session Service": assembles the sale, applies price and discount from the
/// replica, drives TEF and NFC-e emission and writes the result to the local outbox -
/// sale and outbox row in one SQLite transaction.
///
/// The dependencies are the component's edges in the C4 (replica, TEF adapter, NFC-e
/// emitter, outbox). The flow itself lands with the Sale aggregate (Fase 1).
/// </summary>
internal sealed class SaleSessionService(
    ICatalogPriceReplica replica,
    TefAdapter tef,
    NfceEmitter nfce,
    LocalOutbox outbox)
{
    public ICatalogPriceReplica Replica { get; } = replica;

    public TefAdapter Tef { get; } = tef;

    public NfceEmitter Nfce { get; } = nfce;

    public LocalOutbox Outbox { get; } = outbox;
}
