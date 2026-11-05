using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace RetailFlow.Telemetry;

/// <summary>
/// ADR-0013 in one call: traces, metrics and logs, all out through OTLP to the Collector,
/// with the context every signal must carry. Hosts keep Serilog for the console and Seq
/// in development; with <c>writeToProviders</c> on, the same log events also go out here,
/// stamped with the active trace and span ids.
/// </summary>
public static class TelemetrySetup
{
    /// <summary>The sources a RetailFlow trace is made of: ours, Wolverine's handlers and the outbox, and Npgsql.</summary>
    private static readonly string[] Sources = [BusinessMetrics.ActivitySourceName, "Wolverine", "Npgsql"];

    private static readonly string[] Meters = [BusinessMetrics.MeterName, "Wolverine", "Npgsql", "System.Runtime"];

    /// <summary>
    /// Cloud hosts: the exporter follows the standard <c>OTEL_EXPORTER_OTLP_*</c>
    /// settings. Without an endpoint (unit and integration tests) nothing is exported, but
    /// the instruments still exist - so a test can listen to them.
    /// </summary>
    public static IHostApplicationBuilder AddRetailFlowTelemetry(this IHostApplicationBuilder builder, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var otel = Base(builder, serviceName, attributes: []);
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            otel.UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>
    /// The Store Edge: OTLP over HTTP through the gateway, with the device token, and a
    /// disk buffer under the exporter (the OpenTelemetry SDK's persistent retry) so the
    /// hours a store spends offline still reach the dashboards. The Edge's
    /// TelemetryBuffer keeps that folder under its size cap.
    /// </summary>
    public static IHostApplicationBuilder AddRetailFlowEdgeTelemetry(
        this IHostApplicationBuilder builder, string serviceName, EdgeTelemetry edge, Func<IServiceProvider, HttpClient> client)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(edge);

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY"] = "disk",
            ["OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_DIRECTORY_PATH"] = Path.GetFullPath(edge.BufferPath),
        });

        var otel = Base(builder, serviceName, [new("store.id", edge.StoreId.ToString()), new("device.id", edge.DeviceId.ToString())]);
        if (edge.Endpoint is null) return builder;

        foreach (var signal in new[] { "traces", "metrics", "logs" })
        {
            builder.Services.AddOptions<OtlpExporterOptions>(Name(signal)).Configure<IServiceProvider>((o, sp) =>
            {
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
                o.Endpoint = new Uri(edge.Endpoint, $"v1/{signal}");
                o.HttpClientFactory = () => client(sp);
            });
        }

        otel.WithTracing(t => t.AddOtlpExporter(Name("traces"), static _ => { }))
            .WithMetrics(m => m.AddOtlpExporter(Name("metrics"), static _ => { }))
            .WithLogging(l => l.AddOtlpExporter(Name("logs"), static _ => { }));
        return builder;

        static string Name(string signal) => "edge-" + signal;
    }

    private static OpenTelemetryBuilder Base(IHostApplicationBuilder builder, string serviceName, KeyValuePair<string, object>[] attributes)
    {
        var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";
        return builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r
                .AddService(serviceName, serviceVersion: version) // service.version: which build, during a ringed rollout
                .AddAttributes(attributes)
                .AddAttributes([new("deployment.environment.name", builder.Environment.EnvironmentName)]))
            .WithTracing(t => t
                .AddSource(Sources)
                .AddAspNetCoreInstrumentation(o => o.Filter = http => !http.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation())
            .WithMetrics(m => m
                .AddMeter(Meters)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation())
            .WithLogging(static _ => { }, o =>
            {
                o.IncludeFormattedMessage = true;
                o.IncludeScopes = true;
            });
    }
}

/// <summary>Where the Edge's telemetry goes and what it says about itself.</summary>
public sealed class EdgeTelemetry
{
    /// <summary>The gateway's OTLP route (e.g. https://gateway/otlp/); null keeps telemetry local.</summary>
    public Uri? Endpoint { get; init; }

    public string BufferPath { get; init; } = "telemetry";

    /// <summary>Cap on the disk buffer; past it the oldest batches are dropped (ADR-0013: "limite com descarte").</summary>
    public long BufferMaxBytes { get; init; } = 200L * 1024 * 1024;

    public Guid StoreId { get; init; }

    public Guid DeviceId { get; init; }
}
