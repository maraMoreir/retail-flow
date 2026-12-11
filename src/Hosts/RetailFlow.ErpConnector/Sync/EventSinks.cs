using System.Globalization;
using RetailFlow.Contracts.Catalog;
using RetailFlow.Contracts.Customers;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Mapping;
using RetailFlow.ErpIntegration.Strategies;
using RetailFlow.SharedKernel.Identity;
using Wolverine;

namespace RetailFlow.ErpConnector.Sync;

/// <summary>
/// Where canonical data leaves the connector: as integration events, through the durable
/// outbox, to whoever keeps the replica. The connector writes no other module's tables -
/// "touches everything, references nothing" (ADR-0022) - and every product leaves with its
/// internal id from the De-Para, so a code the ERP renames is still the same product.
/// </summary>
public sealed class EventSinks(IMessageBus bus, IMappingStore mappings, string source, TimeProvider time)
{
    private DateTimeOffset _snapshotStartedAt;

    private void SnapshotStarted() => _snapshotStartedAt = time.GetUtcNow();

    private Task SnapshotCompletedAsync(TenantId client) =>
        bus.PublishAsync(new CatalogSnapshotCompletedV1(Guid.CreateVersion7(), client.Value, source, _snapshotStartedAt)).AsTask();

    public ReplicaSinks For() => new(new CatalogSink(this), new PriceSink(this), new StockSink(), new CustomerSink(this));

    private async Task PublishCatalogAsync(TenantId client, IReadOnlyList<CatalogEntry> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var products = new List<CatalogChangedV1.Product>(items.Count);
        foreach (var item in items)
        {
            var id = await mappings.GetOrCreateAsync(client, SyncEntity.Catalog, item.ErpCode, ct);
            products.Add(new CatalogChangedV1.Product(id, item.ErpCode, item.Description, item.Gtin, item.Ncm, item.Cest, item.Unit,
                item.Tax is null ? null : new CatalogChangedV1.Tax(item.Tax.Origin, item.Tax.Cfop, item.Tax.Icms, item.Tax.IcmsRate,
                    item.Tax.FcpRate, item.Tax.IcmsBaseReduction, item.Tax.PisCofins)));
        }

        var bundled = items.Where(i => i.BundledPrice is not null).Select(i => Price(i.BundledPrice!)).ToList();
        await bus.PublishAsync(new CatalogChangedV1(Guid.CreateVersion7(), client.Value, source, products, bundled, time.GetUtcNow()));
    }

    private Task PublishPricesAsync(TenantId client, IReadOnlyList<PriceEntry> items, CancellationToken ct) =>
        items.Count == 0
            ? Task.CompletedTask
            : bus.PublishAsync(new CatalogChangedV1(Guid.CreateVersion7(), client.Value, source, [], [.. items.Select(Price)], time.GetUtcNow())).AsTask();

    private Task PublishPriceSnapshotAsync(TenantId client, IEnumerable<string> ruleIds) =>
        bus.PublishAsync(new PriceSnapshotCompletedV1(Guid.CreateVersion7(), client.Value, source, [.. ruleIds.Order(StringComparer.Ordinal)])).AsTask();

    private async Task PublishCustomersAsync(TenantId client, IReadOnlyList<CustomerEntry> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var customers = new List<CustomersChangedV1.Customer>(items.Count);
        foreach (var item in items)
        {
            var id = await mappings.GetOrCreateAsync(client, SyncEntity.Customer, item.ErpCode, ct);
            customers.Add(new CustomersChangedV1.Customer(id, item.ErpCode, item.Document, item.Name));
        }

        await bus.PublishAsync(new CustomersChangedV1(Guid.CreateVersion7(), client.Value, source, customers));
    }

    /// <summary>
    /// A rule id stable across syncs: the same ERP price, sent twice, is the same rule. The
    /// ERP's own record id when it has one - product and start date alone collapse two
    /// prices that start the same day (one per sales organization, in SAP) into one.
    /// </summary>
    private CatalogChangedV1.Price Price(PriceEntry p) => new(
        p.ErpKey is { Length: > 0 } key
            ? $"{source}:{key}"
            : string.Create(CultureInfo.InvariantCulture, $"{source}:{p.ErpCode}:{p.ValidFrom.UtcDateTime:yyyyMMddHHmmss}"),
        p.ErpCode, p.UnitPrice, p.ValidFrom, p.ValidTo);

    private sealed class CatalogSink(EventSinks owner) : IReplicaSink<CatalogEntry>
    {
        public Task UpsertAsync(TenantId client, IReadOnlyList<CatalogEntry> items, CancellationToken cancellationToken = default) =>
            owner.PublishCatalogAsync(client, items, cancellationToken);

        public Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default)
        {
            owner.SnapshotStarted();
            return Task.CompletedTask;
        }

        public Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => owner.SnapshotCompletedAsync(client);
    }

    /// <summary>
    /// In a snapshot, collects every rule id it publishes; at the end, tells the replica that
    /// these are all of them, so prices the ERP no longer has stop being charged. A snapshot
    /// that dies halfway never completes (FullSnapshotStrategy), so it removes nothing.
    /// </summary>
    private sealed class PriceSink(EventSinks owner) : IReplicaSink<PriceEntry>
    {
        private HashSet<string>? _seen;

        public Task UpsertAsync(TenantId client, IReadOnlyList<PriceEntry> items, CancellationToken cancellationToken = default)
        {
            _seen?.UnionWith(items.Select(i => owner.Price(i).RuleId));
            return owner.PublishPricesAsync(client, items, cancellationToken);
        }

        public Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default)
        {
            _seen = new HashSet<string>(StringComparer.Ordinal);
            return Task.CompletedTask;
        }

        public Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default)
        {
            var seen = _seen ?? throw new InvalidOperationException("A price snapshot completed without having begun.");
            _seen = null;
            return owner.PublishPriceSnapshotAsync(client, seen);
        }
    }

    private sealed class CustomerSink(EventSinks owner) : IReplicaSink<CustomerEntry>
    {
        public Task UpsertAsync(TenantId client, IReadOnlyList<CustomerEntry> items, CancellationToken cancellationToken = default) =>
            owner.PublishCustomersAsync(client, items, cancellationToken);

        public Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// ERP stock is reference data for the POS - the store's own ledger is the source of its
    /// movements (ADR-0007). It is read, so the pipeline is complete; nothing consumes it yet.
    /// </summary>
    private sealed class StockSink : IReplicaSink<StockEntry>
    {
        public Task UpsertAsync(TenantId client, IReadOnlyList<StockEntry> items, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
