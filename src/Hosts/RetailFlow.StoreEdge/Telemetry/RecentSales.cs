using System.Diagnostics.Metrics;
using RetailFlow.Telemetry;

namespace RetailFlow.StoreEdge.Telemetry;

/// <summary>
/// The last hour of sale closes, kept in memory for the fleet check-in: how many, how long
/// the slowest 5% took and how many went out in contingency. The full histogram still goes
/// out by OTLP (ADR-0013); this is the small, always-available summary the Admin's network
/// health reads, even where nobody runs Grafana. It listens to that same histogram, so the
/// two can never disagree about what a sale close is.
/// </summary>
internal sealed class RecentSales : IDisposable
{
    private readonly TimeProvider time;
    private readonly MeterListener _listener = new();

    public RecentSales(TimeProvider time)
        : this(time, listen: true)
    {
    }

    /// <summary>Without listening, only <see cref="Closed"/> feeds it - for a test that must not hear other tests' sales.</summary>
    internal RecentSales(TimeProvider time, bool listen)
    {
        this.time = time;
        if (!listen) return;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == BusinessMetrics.MeterName && instrument.Name == BusinessMetrics.SaleCloseInstrument)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            var emission = "normal";
            foreach (var tag in tags)
            {
                if (tag.Key == "fiscal.emission" && tag.Value is string e) emission = e;
            }

            Closed(TimeSpan.FromSeconds(seconds), emission);
        });
        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();

    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly Queue<(DateTimeOffset At, double Seconds, bool Contingency)> _closes = new();
    private readonly Lock _gate = new();

    public void Closed(TimeSpan elapsed, string emission)
    {
        lock (_gate)
        {
            _closes.Enqueue((time.GetUtcNow(), elapsed.TotalSeconds, emission == "contingency"));
            Trim();
        }
    }

    public (int Sales, double? P95Seconds, int Contingency) LastHour()
    {
        lock (_gate)
        {
            Trim();
            if (_closes.Count == 0) return (0, null, 0);
            var sorted = _closes.Select(c => c.Seconds).Order().ToArray();
            var p95 = sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
            return (sorted.Length, Math.Round(p95, 3), _closes.Count(c => c.Contingency));
        }
    }

    private void Trim()
    {
        var cut = time.GetUtcNow() - Window;
        while (_closes.Count > 0 && _closes.Peek().At < cut) _closes.Dequeue();
    }
}
