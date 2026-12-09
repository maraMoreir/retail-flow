using System.Globalization;
using RetailFlow.Payments;

namespace RetailFlow.StoreEdge.Tef;

/// <summary>
/// A concentrator that approves every card, for development and demonstrations only
/// (<c>Tef:Simulated</c>). It answers like a real one - an NSU, a transaction id and an
/// authorization code - so the till goes through the same path it will take with SiTef or
/// PayGo, refunds included. One rule makes the refusal path testable: an amount ending in ,99 is declined.
/// </summary>
internal sealed class SimulatedConcentrator(TimeProvider time) : ITefConcentrator
{
    public Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (decimal.Remainder(request.Amount.Amount, 1m) == 0.99m)
        {
            throw new TefDeclinedException("Simulated decline: amounts ending in ,99 are refused.");
        }

        var stamp = time.GetUtcNow().ToString("HHmmssfff", CultureInfo.InvariantCulture);
        var id = request.Key.ToString()[..8].ToUpperInvariant();
        return Task.FromResult(new TefReference("SIM" + stamp, "SIM-" + id, "A" + stamp[..6]));
    }

    /// <summary>Refunds always go through, against the original capture's id.</summary>
    public Task<TefReference> RefundAsync(TefRefundRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stamp = time.GetUtcNow().ToString("HHmmssfff", CultureInfo.InvariantCulture);
        return Task.FromResult(new TefReference("SIMEST" + stamp, "EST-" + request.Original.ConcentratorTransactionId, "E" + stamp[..6]));
    }
}
