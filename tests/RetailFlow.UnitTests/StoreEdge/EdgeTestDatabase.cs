using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Fleet;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.UnitTests.StoreEdge;

internal static class EdgeTestDatabase
{
    public const string Key = "test-only-sqlcipher-key";

    public static IEdgeSchema[] Schemas =>
        [new OutboxSchema(), new CashSchema(), new SalesSchema(), new ReturnsSchema(), new CustomersSchema(), new CatalogSchema(), new FiscalSchema(), new TefSchema(), new DeviceSchema()];

    public static LocalDatabase Create(string file, string key = Key) => new(file, key, Schemas);

    public static void Delete(string file)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { file, file + "-wal", file + "-shm" })
        {
            if (File.Exists(f)) File.Delete(f);
        }
    }
}

/// <summary>A throwaway A1, so tests sign for real without a real certificate.</summary>
internal sealed class TestCertificate : ICertificateSource
{
    private readonly byte[] _pfx;

    public TestCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=LOJA DEMO LTDA:12345678000195", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        _pfx = cert.Export(X509ContentType.Pfx);
    }

    public X509Certificate2 Certificate() => X509CertificateLoader.LoadPkcs12(_pfx, null);
}
