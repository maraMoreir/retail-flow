using RetailFlow.StoreEdge.Fleet;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>The fleet agent's view of the TEF compensation queue: Fleet never reaches into Tef itself.</summary>
internal sealed class TefOwedReversals(TefAdapter tef) : IOwedReversals
{
    public async Task<IReadOnlyList<OwedReversal>> OwedAsync(CancellationToken cancellationToken = default) =>
        [.. (await tef.OwedReversalsAsync(cancellationToken)).Select(o =>
            new OwedReversal(o.ConcentratorId, o.AcquirerNsu, o.AuthorizationCode, o.Method, o.Amount, o.AuthorizedAt, o.Problem))];

    public Task StopAsync(IReadOnlyCollection<string> concentratorIds, CancellationToken cancellationToken = default) =>
        tef.StopReversalsAsync(concentratorIds, cancellationToken);
}
