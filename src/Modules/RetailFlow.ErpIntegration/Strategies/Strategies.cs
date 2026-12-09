using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpIntegration.Strategies;

/// <summary>Fetches the whole base and replaces the replica. Runs in a maintenance window.</summary>
public sealed class FullSnapshotStrategy<T>(PageSource<T> source, IReplicaSink<T> sink)
{
    public async Task<SyncOutcome> RunAsync(TenantId client, SyncEntity entity, CancellationToken cancellationToken = default)
    {
        await sink.BeginSnapshotAsync(client, cancellationToken);

        string? position = null;
        int items = 0, pages = 0;
        Page<T> page;
        do
        {
            page = await source(position, cancellationToken);
            await sink.UpsertAsync(client, page.Items, cancellationToken);
            position = page.Watermark;
            items += page.Items.Count;
            pages++;
        }
        while (!page.IsLast);

        // Only now: a snapshot that died halfway must not leave a half-empty replica.
        await sink.CompleteSnapshotAsync(client, cancellationToken);
        return new SyncOutcome(entity, items, pages);
    }
}

/// <summary>
/// Fetches only what changed since the entity's last watermark. The watermark is saved
/// after every page, so a cycle that dies halfway resumes from where it stopped instead
/// of starting over.
/// </summary>
public sealed class DeltaStrategy<T>(PageSource<T> source, IReplicaSink<T> sink, IWatermarkStore watermarks)
{
    public async Task<SyncOutcome> RunAsync(TenantId client, SyncEntity entity, CancellationToken cancellationToken = default)
    {
        var position = await watermarks.GetAsync(client, entity, cancellationToken);
        int items = 0, pages = 0;
        Page<T> page;
        do
        {
            page = await source(position, cancellationToken);
            await sink.UpsertAsync(client, page.Items, cancellationToken);
            if (page.Watermark is not null)
            {
                position = page.Watermark;
                await watermarks.SaveAsync(client, entity, position, cancellationToken);
            }

            items += page.Items.Count;
            pages++;
        }
        while (!page.IsLast);

        return new SyncOutcome(entity, items, pages);
    }
}

/// <summary>
/// For ERPs that push: the connector exposes an endpoint and receives. Nothing to poll -
/// the endpoint hands each payload, already canonical, to <see cref="AcceptAsync"/>.
/// </summary>
public sealed class PushEndpointStrategy<T>(IReplicaSink<T> sink)
{
    public Task AcceptAsync(TenantId client, IReadOnlyList<T> items, CancellationToken cancellationToken = default) =>
        sink.UpsertAsync(client, items, cancellationToken);
}
