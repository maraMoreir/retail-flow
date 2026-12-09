namespace RetailFlow.StoreEdge.Returns;

/// <summary>
/// Returns of the same sale, one at a time (ADR-0017: "return of a return" is checked on
/// write). In the cloud that is an advisory lock in Postgres; the Edge is one process, so
/// a lock in memory is the same guarantee. It is needed because an exchange cannot hold the
/// SQLite write transaction while its NFC-e is issued: between reading the sale's history
/// and writing the return, nobody else may return from that sale.
///
/// Striped, so memory stays bounded however many sales come back; two sales sharing a
/// stripe only wait for each other.
/// </summary>
internal sealed class ReturnLocks
{
    private readonly SemaphoreSlim[] _stripes = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    public async Task<IAsyncDisposable> AcquireAsync(Guid saleId, CancellationToken cancellationToken = default)
    {
        var stripe = _stripes[(saleId.GetHashCode() & int.MaxValue) % _stripes.Length];
        await stripe.WaitAsync(cancellationToken);
        return new Held(stripe);
    }

    private sealed class Held(SemaphoreSlim stripe) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) stripe.Release();
            return ValueTask.CompletedTask;
        }
    }
}
