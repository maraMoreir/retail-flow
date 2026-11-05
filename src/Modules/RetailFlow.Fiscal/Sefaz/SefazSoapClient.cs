using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using RetailFlow.Fiscal.Nfce;

namespace RetailFlow.Fiscal.Sefaz;

/// <summary>
/// SOAP 1.2 client for the NF-e/NFC-e web services, layout 4.00. Mutual TLS with the A1
/// certificate is the HttpClient's handler's job (configured by the host); this class
/// only speaks the protocol: envelopes in, cStat out.
///
/// A short timeout is deliberate (ADR-0006: 5 s target, per state). A customer is waiting
/// at the till; past the timeout the answer is "unreachable", the document goes to
/// contingency, and the key is consulted later instead of being sent blind again.
/// </summary>
public sealed class SefazSoapClient(HttpClient http, SefazEndpoints endpoints, int stateCode, int environment) : ISefazClient
{
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Nfe = NfceXmlBuilder.Ns;
    private const string Wsdl = "http://www.portalfiscal.inf.br/nfe/wsdl/";

    public Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default)
    {
        var body = new XElement(Nfe + "enviNFe", new XAttribute("versao", "4.00"),
            new XElement(Nfe + "idLote", batchId),
            new XElement(Nfe + "indSinc", 1), // synchronous: NFC-e cannot wait for a receipt poll
            XElement.Parse(signedNfeXml));
        return CallAsync(endpoints.Authorization, "NFeAutorizacao4", body, ParseAuthorization, cancellationToken);
    }

    public Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default)
    {
        var body = new XElement(Nfe + "consSitNFe", new XAttribute("versao", "4.00"),
            new XElement(Nfe + "tpAmb", environment),
            new XElement(Nfe + "xServ", "CONSULTAR"),
            new XElement(Nfe + "chNFe", key.Value));
        return CallAsync(endpoints.Consultation, "NFeConsultaProtocolo4", body, ParseWithProtocol, cancellationToken);
    }

    public Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default)
    {
        var body = new XElement(Nfe + "consStatServ", new XAttribute("versao", "4.00"),
            new XElement(Nfe + "tpAmb", environment),
            new XElement(Nfe + "cUF", stateCode.ToString("00", CultureInfo.InvariantCulture)),
            new XElement(Nfe + "xServ", "STATUS"));
        return CallAsync(endpoints.Status, "NFeStatusServico4", body, ParseWithProtocol, cancellationToken);
    }

    public Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default)
    {
        var body = new XElement(Nfe + "envEvento", new XAttribute("versao", "1.00"),
            new XElement(Nfe + "idLote", batchId),
            XElement.Parse(signedEventXml));
        return CallAsync(endpoints.Events, "NFeRecepcaoEvento4", body, ParseEvent, cancellationToken);
    }

    public Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default) =>
        CallAsync(endpoints.Inutilization, "NFeInutilizacao4", XElement.Parse(signedInutilizationXml), ParseWithProtocol, cancellationToken);

    private async Task<SefazAnswer> CallAsync(Uri url, string service, XElement body, Func<XElement, SefazAnswer> parse, CancellationToken cancellationToken)
    {
        var envelope = new XDocument(new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "soap12", Soap.NamespaceName),
            new XElement(Soap + "Body", new XElement(XNamespace.Get(Wsdl + service) + "nfeDadosMsg", body))));

        using var content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/soap+xml") { CharSet = "utf-8" };

        try
        {
            using var response = await http.PostAsync(url, content, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode) return SefazAnswer.Unreachable($"HTTP {(int)response.StatusCode}");

            var result = XDocument.Parse(text).Descendants().FirstOrDefault(e => e.Name.LocalName == "nfeResultMsg")?.Elements().FirstOrDefault();
            return result is null ? SefazAnswer.Unreachable("Empty SOAP result") : parse(result) with { RawXml = result.ToString(SaveOptions.DisableFormatting) };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            // Timeout, connection reset, half a response: none of these means "not received".
            return SefazAnswer.Unreachable(ex.GetType().Name);
        }
    }

    /// <summary>retEnviNFe: 104 means the batch was processed and the verdict is in protNFe.</summary>
    private static SefazAnswer ParseAuthorization(XElement ret)
    {
        var batch = Status(ret);
        if (batch != SefazStatus.BatchProcessed) return new SefazAnswer(true, batch, Reason(ret));

        var prot = ret.Descendants(Nfe + "infProt").FirstOrDefault();
        return prot is null ? new SefazAnswer(true, batch, Reason(ret)) : Protocol(prot);
    }

    /// <summary>retConsSitNFe, retConsStatServ, retInutNFe: verdict at the top, protocol inside when there is one.</summary>
    private static SefazAnswer ParseWithProtocol(XElement ret)
    {
        var prot = ret.Descendants(Nfe + "infProt").FirstOrDefault() ?? ret.Descendants(Nfe + "infInut").FirstOrDefault();
        var code = Status(ret);
        return prot is not null && Status(prot) == code ? Protocol(prot) : new SefazAnswer(true, code, Reason(ret));
    }

    private static SefazAnswer ParseEvent(XElement ret)
    {
        var info = ret.Descendants(Nfe + "infEvento").FirstOrDefault();
        return info is null ? new SefazAnswer(true, Status(ret), Reason(ret)) : Protocol(info);
    }

    private static SefazAnswer Protocol(XElement info) => new(
        true,
        Status(info),
        Reason(info),
        info.Element(Nfe + "nProt")?.Value,
        DateTimeOffset.TryParse(info.Element(Nfe + "dhRecbto")?.Value ?? info.Element(Nfe + "dhRegEvento")?.Value, CultureInfo.InvariantCulture, out var at) ? at : null);

    private static int Status(XElement e) => int.Parse(e.Element(Nfe + "cStat")?.Value ?? "0", CultureInfo.InvariantCulture);

    private static string Reason(XElement e) => e.Element(Nfe + "xMotivo")?.Value ?? string.Empty;
}
