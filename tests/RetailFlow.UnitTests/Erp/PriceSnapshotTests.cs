using RetailFlow.Contracts.Catalog;
using RetailFlow.ErpConnector.Sync;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Mapping;
using RetailFlow.SharedKernel.Identity;
using Wolverine;

namespace RetailFlow.UnitTests.Erp;

/// <summary>
/// A price the ERP deleted or ended must leave the stores: a full price snapshot ends by
/// naming every rule it holds, so the replica can drop the rest.
/// </summary>
public class PriceSnapshotTests
{
    private static readonly TenantId Client = TenantId.From(Guid.CreateVersion7());

    private sealed class NoMappings : IMappingStore
    {
        public Task<Guid?> ResolveAsync(TenantId client, SyncEntity entity, string erpCode, CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);

        public Task<Guid> GetOrCreateAsync(TenantId client, SyncEntity entity, string erpCode, CancellationToken cancellationToken = default) => Task.FromResult(Guid.CreateVersion7());
    }

    private static PriceEntry Price(string key) => new("MAT-1", 10m, DateTimeOffset.UnixEpoch, null, key);

    [Fact]
    public async Task ACompletedSnapshot_NamesEveryRuleOfEveryPage()
    {
        var bus = new TestMessageContext();
        var prices = new EventSinks(bus, new NoMappings(), "SAP", TimeProvider.System).For().Prices;

        await prices.BeginSnapshotAsync(Client);
        await prices.UpsertAsync(Client, [Price("0000000002:99991231")]);
        await prices.UpsertAsync(Client, [Price("0000000001:99991231"), Price("0000000002:99991231")]);
        await prices.CompleteSnapshotAsync(Client);

        var outgoing = bus.AllOutgoing.OfType<Envelope>().Select(e => e.Message).ToList();
        var snapshot = Assert.Single(outgoing.OfType<PriceSnapshotCompletedV1>());
        Assert.Equal((Client.Value, "SAP"), (snapshot.TenantId, snapshot.Source));
        Assert.Equal(["SAP:0000000001:99991231", "SAP:0000000002:99991231"], snapshot.RuleIds);
    }

    [Fact]
    public async Task PricesOutsideASnapshot_NeverRemoveAnything()
    {
        var bus = new TestMessageContext();
        var prices = new EventSinks(bus, new NoMappings(), "SAP", TimeProvider.System).For().Prices;

        await prices.UpsertAsync(Client, [Price("0000000001:99991231")]); // a delta or a push: partial by nature

        Assert.Empty(bus.AllOutgoing.OfType<Envelope>().Select(e => e.Message).OfType<PriceSnapshotCompletedV1>());
    }
}
