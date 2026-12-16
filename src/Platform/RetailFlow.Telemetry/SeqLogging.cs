using Microsoft.Extensions.Configuration;
using Serilog;

namespace RetailFlow.Telemetry;

public static class SeqLogging
{
    /// <summary>
    /// Seq where there is one - dev and staging. Production sends its logs by OTLP only, to
    /// Loki (ADR-0040): an empty <c>Seq:ServerUrl</c> turns this sink off instead of leaving it
    /// retrying an address nobody serves.
    /// </summary>
    public static LoggerConfiguration SeqIfConfigured(this LoggerConfiguration logger, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configuration);
        var url = configuration["Seq:ServerUrl"] ?? "http://localhost:5341";
        return string.IsNullOrWhiteSpace(url) ? logger : logger.WriteTo.Seq(url);
    }
}
