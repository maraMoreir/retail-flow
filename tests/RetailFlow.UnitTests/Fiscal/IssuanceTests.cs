using System.Net;
using System.Xml.Linq;
using RetailFlow.Fiscal.Issuance;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;

namespace RetailFlow.UnitTests.Fiscal;

public class IssuanceTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3));

    private static AccessKey Key(EmissionMode mode, long number) =>
        AccessKey.Compose(35, At, "12345678000195", 65, 1, number, mode, 12345678);

    private static FiscalDocument Doc(EmissionMode mode, long number) =>
        new(Key(mode, number), Guid.CreateVersion7(), At, $"<NFe xmlns=\"{NfceXmlBuilder.Ns}\"><infNFe Id=\"NFe{Key(mode, number)}\"/></NFe>");

    private static Task<FiscalDocument> SignDoc(EmissionMode mode, long number) => Task.FromResult(Doc(mode, number));

    private static SefazAnswer Ok(string protocol = "135260000000001") => new(true, SefazStatus.Authorized, "Autorizado o uso da NF-e", protocol);

    private static SefazAnswer Down => new(true, SefazStatus.ServiceStoppedMomentarily, "Servico paralisado momentaneamente");

    private static SefazAnswer Timeout => SefazAnswer.Unreachable("TaskCanceledException");

    private static SefazAnswer NotFound => new(true, SefazStatus.NotFound, "Rejeicao: NF-e nao consta na base de dados da SEFAZ");

    private sealed class ScriptedSefaz(params SefazAnswer[] answers) : ISefazClient
    {
        private readonly Queue<SefazAnswer> _answers = new(answers);

        public List<string> Calls { get; } = [];

        private Task<SefazAnswer> Next(string call)
        {
            Calls.Add(call);
            return Task.FromResult(_answers.Dequeue());
        }

        public Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default) => Next("authorize");

        public Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default) => Next("consult");

        public Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default) => Next("status");

        public Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default) => Next("event");

        public Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default) => Next("inutilize");
    }

    private static (IssuanceService Service, List<bool> Reports) Service(ISefazClient sefaz, bool contingency = false, long firstNumber = 100)
    {
        var next = firstNumber;
        var reports = new List<bool>();
        return (new IssuanceService(sefaz, () => Task.FromResult(next++), () => contingency, reports.Add), reports);
    }

    [Fact]
    public async Task Authorized_PrintsWithTheProtocol()
    {
        var (service, reports) = Service(new ScriptedSefaz(Ok("P1")));

        var outcome = await service.IssueAsync(SignDoc);

        Assert.Equal((FiscalDocumentStatus.Authorized, "P1"), (outcome.Printed.Status, outcome.Printed.Protocol));
        Assert.Null(outcome.Superseded);
        Assert.Equal([true], reports);
    }

    [Fact]
    public async Task ATimeout_PrintsAContingencyCopyUnderTheNextNumber_AndSupersedesTheOriginal()
    {
        var (service, reports) = Service(new ScriptedSefaz(Timeout));

        var outcome = await service.IssueAsync(SignDoc);

        Assert.Equal((EmissionMode.OfflineContingency, 101L), (outcome.Printed.Key.Mode, outcome.Printed.Key.Number));
        Assert.Equal(FiscalDocumentStatus.PendingTransmission, outcome.Printed.Status);
        Assert.Equal(FiscalDocumentStatus.Superseded, outcome.Superseded!.Status);
        Assert.Equal(outcome.Printed.Key, outcome.Superseded.SupersededBy);
        Assert.Equal([false], reports); // feeds the Contingency Controller's hysteresis
    }

    [Fact]
    public async Task ASupersededOriginal_ThatSefazDidAuthorize_MustBeCancelled()
    {
        // The timeout hid an authorization: two authorized documents for one sale.
        var (service, _) = Service(new ScriptedSefaz(Timeout, Ok("P-HIDDEN")));
        var outcome = await service.IssueAsync(SignDoc);

        await service.ReconcileAsync([outcome.Superseded!]);

        Assert.Equal(FollowUp.Cancel, outcome.Superseded!.FollowUp);
        Assert.Equal("P-HIDDEN", outcome.Superseded.Protocol);
    }

    [Fact]
    public async Task ASupersededOriginal_ThatNeverArrived_HasItsNumberInutilized()
    {
        var (service, _) = Service(new ScriptedSefaz(Timeout, NotFound));
        var outcome = await service.IssueAsync(SignDoc);

        await service.ReconcileAsync([outcome.Superseded!]);

        Assert.Equal(FollowUp.Inutilize, outcome.Superseded!.FollowUp);
    }

    [Fact]
    public async Task ServiceDown_GoesToContingency_Too()
    {
        var (service, _) = Service(new ScriptedSefaz(Down));

        var outcome = await service.IssueAsync(SignDoc);

        Assert.True(outcome.Printed.IsContingency);
    }

    [Fact]
    public async Task ARejection_StopsTheFlow_NothingIsPrintedInContingency()
    {
        var (service, _) = Service(new ScriptedSefaz(new SefazAnswer(true, 778, "Rejeicao: NCM inexistente")));

        var outcome = await service.IssueAsync(SignDoc);

        Assert.Equal(FiscalDocumentStatus.Rejected, outcome.Printed.Status);
        Assert.Null(outcome.Superseded);
    }

    [Fact]
    public async Task ADuplicate_IsResolvedByConsultingTheKey_NeverByResending()
    {
        var sefaz = new ScriptedSefaz(new SefazAnswer(true, SefazStatus.Duplicate, "Duplicidade de NF-e"), Ok("P-EXISTING"));
        var (service, _) = Service(sefaz);

        var outcome = await service.IssueAsync(SignDoc);

        Assert.Equal(["authorize", "consult"], sefaz.Calls);
        Assert.Equal("P-EXISTING", outcome.Printed.Protocol);
    }

    [Fact]
    public async Task InContingency_TheTillDoesNotWaitForSefazAtAll()
    {
        var sefaz = new ScriptedSefaz();
        var (service, _) = Service(sefaz, contingency: true);

        var outcome = await service.IssueAsync(SignDoc);

        Assert.True(outcome.Printed.IsContingency);
        Assert.Empty(sefaz.Calls);
    }

    [Fact]
    public async Task Transmission_KeepsTheOrder_AndStopsWhenSefazIsDownAgain()
    {
        var first = Doc(EmissionMode.OfflineContingency, 1);
        var second = new FiscalDocument(Key(EmissionMode.OfflineContingency, 2), Guid.CreateVersion7(), At.AddMinutes(1), "<x/>");
        var third = new FiscalDocument(Key(EmissionMode.OfflineContingency, 3), Guid.CreateVersion7(), At.AddMinutes(2), "<x/>");
        var (service, _) = Service(new ScriptedSefaz(Ok("P1"), Timeout));

        await service.TransmitAsync([third, first, second]);

        Assert.Equal(FiscalDocumentStatus.Authorized, first.Status);
        Assert.Equal(FiscalDocumentStatus.PendingTransmission, second.Status); // not lost, not skipped
        Assert.Equal(FiscalDocumentStatus.PendingTransmission, third.Status);
    }

    [Fact]
    public void ContingencyPastTheStatesDeadline_IsOverdue()
    {
        var doc = Doc(EmissionMode.OfflineContingency, 1);
        var deadlines = FiscalDeadlines.For("SP", new Dictionary<string, FiscalDeadlines> { ["SP"] = new(TimeSpan.FromMinutes(30), TimeSpan.FromHours(24)) });

        Assert.False(doc.IsOverdue(At.AddHours(23), deadlines));
        Assert.True(doc.IsOverdue(At.AddHours(25), deadlines));
    }

    [Fact]
    public void TheCancellationEvent_IsKeyedByEventTypeKeyAndSequence()
    {
        var key = Key(EmissionMode.Normal, 100);

        var evento = FiscalEventsXml.Cancellation(key, "135260000000001", "Venda cancelada a pedido do cliente", At, 2);

        Assert.Equal("ID110111" + key.Value + "01", evento.Descendants(NfceXmlBuilder.Ns + "infEvento").Single().Attribute("Id")!.Value);
        Assert.Throws<ArgumentException>(() => FiscalEventsXml.Cancellation(key, "1", "curto", At, 2));
    }

    [Fact]
    public void TheInutilization_IsKeyedByStateYearCnpjModelSeriesAndRange()
    {
        var inut = FiscalEventsXml.Inutilization(35, 2026, "12345678000195", 65, 1, 100, 100, "Numero nao utilizado apos contingencia", 2);

        Assert.Equal("ID" + "35" + "26" + "12345678000195" + "65" + "001" + "000000100" + "000000100", inut.Descendants(NfceXmlBuilder.Ns + "infInut").Single().Attribute("Id")!.Value);
    }

    // --- the SOAP client --------------------------------------------------------------

    private static SefazSoapClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpClient(new Stub(respond)), SefazEndpoints.SaoPauloNfceHomologation, 35, 2);

    private static HttpResponseMessage Soap(string service, string result) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $"<soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\"><soap:Body>" +
            $"<nfeResultMsg xmlns=\"http://www.portalfiscal.inf.br/nfe/wsdl/{service}\">{result}</nfeResultMsg></soap:Body></soap:Envelope>"),
    };

    [Fact]
    public async Task TheClient_ReadsTheVerdictInsideABatchProcessed104()
    {
        HttpRequestMessage? sent = null;
        string? sentBody = null;
        var client = Client(r =>
        {
            sent = r;
            sentBody = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Soap("NFeAutorizacao4",
                "<retEnviNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\" versao=\"4.00\"><cStat>104</cStat><xMotivo>Lote processado</xMotivo>" +
                "<protNFe versao=\"4.00\"><infProt><chNFe>x</chNFe><dhRecbto>2026-11-15T10:30:02-03:00</dhRecbto><nProt>135260000000001</nProt>" +
                "<cStat>100</cStat><xMotivo>Autorizado o uso da NF-e</xMotivo></infProt></protNFe></retEnviNFe>");
        });

        var answer = await client.AuthorizeAsync(Doc(EmissionMode.Normal, 1).SignedXml, 1);

        Assert.True(answer.Authorized);
        Assert.Equal("135260000000001", answer.Protocol);
        Assert.Equal("POST", sent!.Method.Method);
        var body = XDocument.Parse(sentBody!);
        Assert.Equal("http://www.w3.org/2003/05/soap-envelope", body.Root!.Name.NamespaceName);
        Assert.Equal("1", body.Descendants(NfceXmlBuilder.Ns + "indSinc").Single().Value);
    }

    [Fact]
    public async Task TheClient_ReportsATimeoutAsUnreachable_NotAsARejection()
    {
        var client = Client(_ => throw new TaskCanceledException());

        var answer = await client.ConsultAsync(Key(EmissionMode.Normal, 1));

        Assert.False(answer.Reached);
    }

    [Fact]
    public async Task TheClient_ReadsNotFoundFromAConsultation()
    {
        var client = Client(_ => Soap("NFeConsultaProtocolo4",
            "<retConsSitNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\" versao=\"4.00\"><cStat>217</cStat><xMotivo>NF-e nao consta</xMotivo></retConsSitNFe>"));

        var answer = await client.ConsultAsync(Key(EmissionMode.Normal, 1));

        Assert.Equal((true, SefazStatus.NotFound), (answer.Reached, answer.StatusCode));
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null) await request.Content.LoadIntoBufferAsync(cancellationToken);
            return respond(request);
        }
    }
}
