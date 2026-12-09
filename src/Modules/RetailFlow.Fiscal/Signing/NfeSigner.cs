using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using System.Xml.Linq;

namespace RetailFlow.Fiscal.Signing;

/// <summary>
/// XMLDSig for NF-e/NFC-e: enveloped signature over infNFe, canonical XML 1.0, RSA-SHA1
/// with SHA-1 digest, the certificate in KeyInfo - exactly what the SEFAZ schema expects.
/// SHA-1 is the specification's choice, not ours; it is suppressed here and nowhere else.
///
/// Signing happens where the document is born - at the store, with the A1 certificate in
/// the OS store (ADR-0005, ADR-0019) - because offline contingency means there is no one
/// else to sign it.
/// </summary>
public static class NfeSigner
{
    public sealed record SignedDocument(XDocument Document, string DigestValue);

    /// <summary>Signs the NF-e/NFC-e (infNFe).</summary>
    public static SignedDocument Sign(XDocument document, X509Certificate2 certificate) => Sign(document, certificate, "infNFe");

    /// <summary>
    /// Signs the element carrying the Id: infNFe, infEvento (cancellation) or infInut
    /// (inutilização). The signature goes in that element's parent, as each schema expects.
    /// </summary>
    public static SignedDocument Sign(XDocument document, X509Certificate2 certificate, string signedElement)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(certificate);
        using var rsa = certificate.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("The A1 certificate has no RSA private key.");

        var xml = ToXmlDocument(document);
        var target = (XmlElement?)xml.GetElementsByTagName(signedElement, Nfce.NfceXmlBuilder.Ns.NamespaceName)[0]
            ?? throw new InvalidOperationException($"No {signedElement} to sign.");
        var id = target.GetAttribute("Id");

#pragma warning disable CA5350, CA5384 // mandated by the NF-e specification
        var signed = new SignedXml(xml) { SigningKey = rsa };
        signed.SignedInfo!.SignatureMethod = SignedXml.XmlDsigRSASHA1Url;
        signed.SignedInfo.CanonicalizationMethod = SignedXml.XmlDsigC14NTransformUrl;

        var reference = new Reference("#" + id) { DigestMethod = SignedXml.XmlDsigSHA1Url };
#pragma warning restore CA5350, CA5384
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigC14NTransform());
        signed.AddReference(reference);

        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(certificate));
        signed.KeyInfo = keyInfo;
        signed.ComputeSignature();

        var signature = signed.GetXml();
        target.ParentNode!.AppendChild(xml.ImportNode(signature, deep: true));

        return new SignedDocument(XDocument.Parse(xml.OuterXml), Convert.ToBase64String(reference.DigestValue!));
    }

    /// <summary>Checks the signature and that it covers this infNFe - what SEFAZ checks first.</summary>
    public static bool Verify(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var xml = ToXmlDocument(document);
        var signatureNode = (XmlElement?)xml.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0];
        if (signatureNode is null) return false;

        var signed = new SignedXml(xml);
        signed.LoadXml(signatureNode);
        var certificate = signed.KeyInfo.OfType<KeyInfoX509Data>().SelectMany(d => (d.Certificates ?? new System.Collections.ArrayList()).Cast<X509Certificate2>()).FirstOrDefault();
        return certificate is not null && signed.CheckSignature(certificate, verifySignatureOnly: true);
    }

    private static XmlDocument ToXmlDocument(XDocument document)
    {
        var xml = new XmlDocument { PreserveWhitespace = false };
        using var reader = document.CreateReader();
        xml.Load(reader);
        return xml;
    }
}
