using System.Net.Http.Json;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.StoreEdge.Fiscal;

namespace RetailFlow.StoreEdge.Fleet;

internal sealed record CheckInAnswer(Release? Target, string? CertificateStage, IReadOnlyList<string>? StopReversals = null);

/// <summary>
/// The Edge's half of the fleet conversation (ADR-0025/0026): every cycle it tells the
/// cloud what it runs, how its last update went and when its A1 expires; the answer says
/// which release its ring is on and how urgent the certificate is. A target different
/// from the running version is handed to the <see cref="UpdateAgent"/> - outside store
/// hours only, because an update never competes with a sale.
/// </summary>
internal sealed partial class FleetAgent(
    EdgeIdentity identity,
    UpdateAgent updates,
    ICertificateSource certificate,
    FiscalSettings fiscal,
    IHttpClientFactory clients,
    FleetSettings settings,
    TimeProvider time,
    ILogger<FleetAgent> logger,
    IEdgeHealthSource? health = null,
    IOwedReversals? reversals = null) : BackgroundService
{
    public const string CheckInPath = "edge/v1/check-in";

    public static string RunningVersion => typeof(FleetAgent).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(settings.CheckInMinutes), time);
        do
        {
            try
            {
                await CheckInOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !stoppingToken.IsCancellationRequested)
            {
                LogOffline(logger);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<CheckInAnswer?> CheckInOnceAsync(CancellationToken ct = default)
    {
        if (await identity.CurrentAsync(ct) is null) return null; // not enrolled yet: nothing to say, no one to say it as

        using var response = await clients.CreateClient(Sync.CloudSyncWorker.HttpClientName).PostAsJsonAsync(CheckInPath, new
        {
            version = RunningVersion,
            contract = settings.ContractVersion,
            updateStatus = updates.Status.ToString(),
            certificate = CertificateReport(),
            health = health is null ? null : await health.ReadAsync(ct),
            owedReversals = reversals is null ? null : await reversals.OwedAsync(ct),
        }, ct);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<CheckInAnswer>(ct);
        if (answer is null) return null;

        if (answer.StopReversals is { Count: > 0 } stop && reversals is not null)
        {
            await reversals.StopAsync(stop, ct); // concluded by the back office: retrying would refund twice
            LogStopped(logger, stop.Count);
        }

        if (answer.CertificateStage is { } stage && stage != nameof(CertificateStage.Valid))
        {
            LogCertificate(logger, stage); // the store sees it on the till too; the Admin already has it
        }

        if (answer.Target is { } target && target.Version != RunningVersion && InMaintenanceWindow())
        {
            var status = await updates.ApplyAsync(target, ct);
            LogUpdate(logger, target.Version, status);
        }

        return answer;
    }

    private object? CertificateReport()
    {
        if (string.IsNullOrEmpty(fiscal.CertificateThumbprint)) return null;
        using var a1 = certificate.Certificate();
        return new { thumbprint = a1.Thumbprint, notAfter = new DateTimeOffset(a1.NotAfter.ToUniversalTime(), TimeSpan.Zero) };
    }

    private bool InMaintenanceWindow()
    {
        var hour = time.GetLocalNow().Hour;
        return settings.WindowStartHour <= settings.WindowEndHour
            ? hour >= settings.WindowStartHour && hour < settings.WindowEndHour
            : hour >= settings.WindowStartHour || hour < settings.WindowEndHour;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} owed card reversal(s) concluded by the back office; no longer retried")]
    private static partial void LogStopped(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Fleet check-in skipped: cloud unreachable")]
    private static partial void LogOffline(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A1 certificate stage is {Stage}")]
    private static partial void LogCertificate(ILogger logger, string stage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update to {Version} finished as {Status}")]
    private static partial void LogUpdate(ILogger logger, string version, UpdateStatus status);
}

internal sealed class FleetSettings
{
    public int CheckInMinutes { get; init; } = 15;

    public int ContractVersion { get; init; } = 1;

    /// <summary>Local hours when an update may be staged; default 02:00-05:00, when the store is closed.</summary>
    public int WindowStartHour { get; init; } = 2;

    public int WindowEndHour { get; init; } = 5;
}
