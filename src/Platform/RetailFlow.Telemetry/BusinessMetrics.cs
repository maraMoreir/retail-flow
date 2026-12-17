using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace RetailFlow.Telemetry;

/// <summary>
/// The business SLIs of ADR-0013 - what says whether a store can sell, not whether a CPU
/// is busy. One meter, one set of names, so the code and the Grafana panels agree.
/// <para>
/// Cardinality (ADR-0013, the Loki/Mimir caveat): <c>store.id</c> is a fine label;
/// <c>sale.id</c> and fiscal keys are not - they go on spans and log lines, never on
/// metrics. On the Edge the store and device are resource attributes, so its instruments
/// carry no store tag at all.
/// </para>
/// </summary>
public static class BusinessMetrics
{
    public const string MeterName = "RetailFlow.Business";
    public const string ActivitySourceName = "RetailFlow";

    public const string SaleCloseInstrument = "retailflow.sale.close.duration";

    public static readonly ActivitySource Activities = new(ActivitySourceName);

    private static readonly Meter Meter = new(MeterName, "1.0");

    private static readonly Histogram<double> SaleClose = Meter.CreateHistogram(
        SaleCloseInstrument, unit: "s",
        description: "From the till asking to close the sale to the receipt being ready - the SLI the operator feels (p50/p95/p99).",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2, 3, 5, 8, 13, 20, 30] });

    private static readonly Counter<long> FiscalDocuments = Meter.CreateCounter<long>(
        "retailflow.fiscal.documents", unit: "{document}",
        description: "NFC-e issued, by emission mode and outcome; contingency over total is the contingency rate per store.");

    private static readonly Gauge<long> OutboxPending = Meter.CreateGauge<long>(
        "retailflow.edge.outbox.pending", unit: "{message}",
        description: "Messages the cloud has not confirmed yet. Growing while online means sync is stuck.");

    private static readonly Counter<long> SyncVerdicts = Meter.CreateCounter<long>(
        "retailflow.edge.sync.messages", unit: "{message}",
        description: "Edge messages received by the cloud, by store and verdict.");

    private static readonly Gauge<double> LastSync = Meter.CreateGauge<double>(
        "retailflow.edge.sync.last", unit: "s",
        description: "Unix time of each store's last sync; time() minus this is the 'stores behind for more than N minutes' alert.");

    private static long _catalogAppliedAt;

    static BusinessMetrics()
    {
        Meter.CreateObservableGauge(
            "retailflow.edge.price.age", PriceAge, unit: "s",
            description: "Seconds since the Edge last applied a catalog/price delta (ADR-0009): how stale the shelf price can be.");
    }

    // --- Edge -------------------------------------------------------------------------

    public static void SaleClosed(TimeSpan elapsed, string emission) =>
        SaleClose.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("fiscal.emission", emission));

    public static void FiscalDocumentIssued(string emission, string outcome) =>
        FiscalDocuments.Add(1, new KeyValuePair<string, object?>("fiscal.emission", emission), new KeyValuePair<string, object?>("fiscal.outcome", outcome));

    public static void OutboxBacklog(long pending) => OutboxPending.Record(pending);

    public static void CatalogApplied(DateTimeOffset at) => Interlocked.Exchange(ref _catalogAppliedAt, at.ToUnixTimeMilliseconds());

    /// <summary>When this process last applied a catalog/price delta; null before the first one.</summary>
    public static DateTimeOffset? CatalogAppliedAt =>
        Interlocked.Read(ref _catalogAppliedAt) is var ms and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    // --- cloud ------------------------------------------------------------------------

    public static void EdgeSynced(Guid storeId, DateTimeOffset at, IEnumerable<int> verdicts)
    {
        ArgumentNullException.ThrowIfNull(verdicts);
        var store = new KeyValuePair<string, object?>("store.id", storeId.ToString());
        LastSync.Record(at.ToUnixTimeMilliseconds() / 1000d, store);
        foreach (var status in verdicts)
        {
            SyncVerdicts.Add(1, store, new KeyValuePair<string, object?>("verdict", Verdict(status)));
        }
    }

    private static string Verdict(int status) => status switch
    {
        >= 200 and < 300 => "accepted",
        409 => "duplicate",
        >= 400 and < 500 => "rejected",
        _ => "failed",
    };

    private static IEnumerable<Measurement<double>> PriceAge()
    {
        var applied = Interlocked.Read(ref _catalogAppliedAt);
        if (applied == 0) yield break; // never synced yet: no sample beats a made-up one
        yield return new Measurement<double>((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - applied) / 1000d);
    }
}
