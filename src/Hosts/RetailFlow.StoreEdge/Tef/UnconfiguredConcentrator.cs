using RetailFlow.Payments;

namespace RetailFlow.StoreEdge.Tef;

/// <summary>
/// Stand-in until the store's concentrator (SiTef, PayGo...) is configured: it behaves
/// like an unreachable concentrator, so cards fall under the floor-limit rule instead of
/// failing in some other way. The real client speaks the vendor's protocol and needs the
/// vendor's SDK and certification - it replaces this class, nothing else changes.
/// </summary>
internal sealed class UnconfiguredConcentrator : ITefConcentrator
{
    public Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default) =>
        throw new TefUnavailableException("No TEF concentrator configured for this store.");
}
