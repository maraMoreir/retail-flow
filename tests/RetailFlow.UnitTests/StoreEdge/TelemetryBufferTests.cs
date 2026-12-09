using Microsoft.Extensions.Logging.Abstractions;
using RetailFlow.StoreEdge.Telemetry;
using RetailFlow.Telemetry;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>ADR-0013: the offline buffer keeps the most recent telemetry and never outgrows its cap.</summary>
public sealed class TelemetryBufferTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "rf-otel-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void OverTheCap_TheOldestBatchesGoFirst()
    {
        var traces = Directory.CreateDirectory(Path.Combine(_folder, "traces")).FullName;
        var start = DateTime.UtcNow.AddHours(-3);
        for (var i = 0; i < 5; i++)
        {
            var file = Path.Combine(traces, $"batch-{i}.blob");
            File.WriteAllBytes(file, new byte[100]);
            File.SetLastWriteTimeUtc(file, start.AddMinutes(i));
        }

        var buffer = new TelemetryBuffer(new EdgeTelemetry { BufferPath = _folder, BufferMaxBytes = 250 }, TimeProvider.System, NullLogger<TelemetryBuffer>.Instance);

        Assert.Equal(3, buffer.Trim());
        Assert.Equal(["batch-3.blob", "batch-4.blob"], Directory.GetFiles(traces).Select(Path.GetFileName).Order());
        Assert.Equal(0, buffer.Trim()); // under the cap: nothing more goes
    }

    [Fact]
    public void WithNothingBuffered_ThereIsNothingToTrim() =>
        Assert.Equal(0, new TelemetryBuffer(new EdgeTelemetry { BufferPath = _folder }, TimeProvider.System, NullLogger<TelemetryBuffer>.Instance).Trim());

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
