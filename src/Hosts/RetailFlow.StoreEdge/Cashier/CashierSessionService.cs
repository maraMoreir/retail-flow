using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Cashier;

/// <summary>
/// C4 "Cashier Session Service": opening, withdrawal (sangria), supply (suprimento) and
/// closing with a blind count, driving the <see cref="RetailFlow.Cashier.CashSession"/>
/// aggregate. Every movement goes to the local outbox.
///
/// Persisting CashSession in SQLite is the open item here: the cloud persistence uses
/// jsonb and xmin, which SQLite does not have (docs/CRONOGRAMA.md, Fase 2).
/// </summary>
internal sealed class CashierSessionService(LocalOutbox outbox)
{
    public LocalOutbox Outbox { get; } = outbox;
}
