using Microsoft.Extensions.Options;
using RetailFlow.Fiscal.Issuance;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;

namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>
/// The fiscal back office of the store, off the till's path:
/// <list type="number">
/// <item>probes SEFAZ status while in contingency - leaving it takes successful probes,
/// not one lucky sale (ADR-0006 hysteresis);</item>
/// <item>transmits the contingency copies, oldest first;</item>
/// <item>consults every document whose fate is unknown;</item>
/// <item>carries out what reconciliation decided: cancel the original SEFAZ did authorize
/// behind a timeout, inutilize the number that never arrived.</item>
/// </list>
/// It asks "did SEFAZ answer?", never "are we online?" - the cloud being down has nothing
/// to do with fiscal contingency (ADR-0029).
/// </summary>
internal sealed partial class FiscalTransmissionWorker(
    ISefazClient sefaz,
    ContingencyController contingency,
    EdgeFiscalDocuments documents,
    ICertificateSource certificates,
    FiscalSettings settings,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<FiscalTransmissionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.SyncIntervalSeconds)), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogCycleFailed(logger, ex);
            }
        }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (contingency.Current == EmissionType.OfflineContingency)
        {
            var status = await sefaz.StatusAsync(cancellationToken);
            if (status.Reached && status.StatusCode == SefazStatus.ServiceRunning) contingency.RecordSefazSuccess();
            else contingency.RecordSefazFailure();
        }

        var unsettled = await documents.UnsettledAsync(cancellationToken);
        if (unsettled.Count == 0) return;

        var issuance = new IssuanceService(sefaz, () => throw new InvalidOperationException("No issuing here."), () => false, _ => { });
        if (contingency.Current == EmissionType.Normal)
        {
            await issuance.TransmitAsync(unsettled, cancellationToken);
        }

        await issuance.ReconcileAsync(unsettled, cancellationToken);
        await FollowUpAsync(unsettled.Where(d => d.FollowUp != FollowUp.None), cancellationToken);

        foreach (var document in unsettled) await documents.SaveAsync(document, null, cancellationToken);
    }

    private async Task FollowUpAsync(IEnumerable<FiscalDocument> pending, CancellationToken cancellationToken)
    {
        using var certificate = certificates.Certificate();
        foreach (var document in pending)
        {
            if (document.FollowUp == FollowUp.Cancel && document.Protocol is { } protocol)
            {
                var evento = FiscalEventsXml.Cancellation(document.Key, protocol,
                    "Emitida em contingencia apos timeout; documento original cancelado", time.GetLocalNow(), settings.Environment);
                var signed = NfeSigner.Sign(evento, certificate, "infEvento");
                var answer = await sefaz.SendEventAsync(signed.Document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting), document.Key.Number, cancellationToken);
                if (answer.Reached && answer.StatusCode is SefazStatus.EventRegistered or SefazStatus.EventRegisteredNotLinked)
                {
                    document.MarkCancelled(answer.Protocol ?? string.Empty);
                }
            }
            else if (document.FollowUp == FollowUp.Inutilize)
            {
                var inut = FiscalEventsXml.Inutilization(settings.StateCode, document.IssuedAt.Year, settings.Cnpj, NfceDocument.Model,
                    settings.Series, document.Key.Number, document.Key.Number, "Numero nao utilizado: venda emitida em contingencia", settings.Environment);
                var signed = NfeSigner.Sign(inut, certificate, "infInut");
                var answer = await sefaz.InutilizeAsync(signed.Document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting), cancellationToken);
                if (answer.Reached && answer.StatusCode == SefazStatus.Inutilized) document.MarkInutilized();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fiscal transmission cycle failed; it will run again")]
    private static partial void LogCycleFailed(ILogger logger, Exception ex);
}
