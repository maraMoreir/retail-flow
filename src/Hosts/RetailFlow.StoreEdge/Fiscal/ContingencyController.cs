namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>NFC-e emission type (tpEmis).</summary>
internal enum EmissionType
{
    Normal = 1,
    OfflineContingency = 9,
}

/// <summary>
/// C4 "Contingency Controller": decides whether a document goes out normal (tpEmis=1)
/// or in offline contingency (tpEmis=9).
///
/// Hysteresis on purpose. Flipping to contingency on the first timeout would put a
/// healthy store into contingency on every hiccup; flipping back on the first success
/// would bounce on a flapping link. So it takes several consecutive failures to enter
/// and several consecutive successes to leave. The till never sees the mode - the
/// Local API contract is the same either way.
/// </summary>
internal sealed class ContingencyController(int failuresToEnter = 3, int successesToLeave = 2)
{
    private readonly Lock _gate = new();
    private int _failures;
    private int _successes;

    public EmissionType Current { get; private set; } = EmissionType.Normal;

    public void RecordSefazFailure()
    {
        lock (_gate)
        {
            _successes = 0;
            if (++_failures >= failuresToEnter) Current = EmissionType.OfflineContingency;
        }
    }

    public void RecordSefazSuccess()
    {
        lock (_gate)
        {
            _failures = 0;
            if (Current == EmissionType.OfflineContingency && ++_successes >= successesToLeave)
            {
                Current = EmissionType.Normal;
                _successes = 0;
            }
        }
    }
}
