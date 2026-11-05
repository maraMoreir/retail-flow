using System.Security.Cryptography.X509Certificates;

namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>
/// C4 "Signer": signs the XML with the A1 certificate kept in the operating system's
/// protected store. The certificate lives in the store because offline contingency
/// means signing locally - there is no cloud to sign for us when the link is down.
/// </summary>
internal interface ISigner
{
    string Sign(string unsignedXml);
}

internal sealed class CertificateStoreSigner(string thumbprint) : ISigner
{
    /// <summary>Finds the A1 certificate by thumbprint; never from a file on disk.</summary>
    public X509Certificate2 FindCertificate()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: true) is [var cert, ..]
            ? cert
            : throw new InvalidOperationException($"A1 certificate {thumbprint} not found in LocalMachine\\My.");
    }

    public string Sign(string unsignedXml) =>
        throw new NotImplementedException("XMLDSig over infNFe lands in Fase 2 (docs/CRONOGRAMA.md).");
}

/// <summary>
/// C4 "NFC-e Emitter": builds the NFC-e XML, takes a number from the local range, signs
/// it and hands it to the Contingency Controller's decision (normal or tpEmis=9).
/// </summary>
internal sealed class NfceEmitter(NumberRangeStore numbers, ISigner signer, ContingencyController contingency)
{
    public const int NfceModel = 65;

    public NumberRangeStore Numbers { get; } = numbers;

    public ISigner Signer { get; } = signer;

    public EmissionType NextEmissionType => contingency.Current;
}
