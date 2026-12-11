using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector.Adapters;

/// <summary>
/// Where file-based ERPs drop and pick up files. In production it is the SFTP server the
/// customer's job writes to; this implementation reads a folder (the SFTP mount or a sync
/// agent's target), which is how the connector tests it.
/// </summary>
public interface IFileDrop
{
    /// <summary>The newest file matching the pattern, or null.</summary>
    Task<string?> LatestAsync(string pattern, CancellationToken cancellationToken = default);

    Task WriteAsync(string name, string content, CancellationToken cancellationToken = default);
}

public sealed class FolderFileDrop(string inbound, string outbound) : IFileDrop
{
    public async Task<string?> LatestAsync(string pattern, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(inbound)) return null;
        var file = new DirectoryInfo(inbound).EnumerateFiles(pattern).OrderByDescending(f => f.Name, StringComparer.Ordinal).FirstOrDefault();
        return file is null ? null : await File.ReadAllTextAsync(file.FullName, Encoding.UTF8, cancellationToken);
    }

    /// <summary>Write-once: a file that is already there is not written again.</summary>
    public async Task WriteAsync(string name, string content, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outbound);
        if (File.Exists(Path.Combine(outbound, name))) return;
        var temp = Path.Combine(outbound, name + ".part");
        await File.WriteAllTextAsync(temp, content, Encoding.UTF8, cancellationToken);
        File.Move(temp, Path.Combine(outbound, name), overwrite: false); // the ERP's job never sees half a file
    }
}

/// <summary>
/// Sankhya by file (C4: "Sankhya · SFTP"): the catalog as a full CSV, prices pushed by the
/// ERP (received at the push endpoint and read from here), no stock port at all - Sankhya
/// does not expose stock to this connector. Customers (partners, TGFPAR) as a full CSV of
/// people with a CPF - only code, name and CPF are read (ADR-0027). Sales go out as one CSV per sale, named by its
/// id, so a resend overwrites nothing and is ignored by the ERP's import.
/// </summary>
internal sealed class SankhyaAdapter(IFileDrop files) : IErpAdapter, ICatalogProvider, IPriceProvider, ICustomerProvider, ISalesPublisher
{
    private readonly ConcurrentQueue<PriceEntry> _pushed = new();

    public string Name => "Sankhya";

    public ErpCapabilities Capabilities { get; } = new()
    {
        Catalog = SyncMode.FullSnapshot,
        Pricing = SyncMode.Push,
        Stock = SyncMode.None,
        Customers = SyncMode.FullSnapshot,
        PublishesSales = true,
    };

    /// <summary>catalogo_*.csv: CODPROD;DESCRPROD;REFERENCIA(GTIN);NCM;CODVOL;CEST;ORIGEM;CFOP;CST;ALIQICMS</summary>
    public async Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var csv = await files.LatestAsync("catalogo_*.csv", cancellationToken);
        if (csv is null) return new Page<CatalogEntry>([], watermark, true);

        var items = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1)
            .Select(line => line.Split(';'))
            .Select(c => new CatalogEntry(c[0], c[1], Empty(c[2]), Empty(c[3]), c[4], Empty(c[5]),
                new CanonicalTax(int.Parse(c[6], CultureInfo.InvariantCulture), c[7], c[8], decimal.Parse(c[9], CultureInfo.InvariantCulture))))
            .ToList();
        return new Page<CatalogEntry>(items, null, true);
    }

    /// <summary>
    /// clientes_*.csv: CODPARC;NOMEPARC;TIPPESSOA;CGC_CPF. People (TIPPESSOA = F) with a valid
    /// CPF; companies and malformed documents never leave the file. The replica only touches
    /// a row that changed, so reading the whole file each cycle costs no churn downstream.
    /// </summary>
    public async Task<Page<CustomerEntry>> GetCustomersAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var csv = await files.LatestAsync("clientes_*.csv", cancellationToken);
        if (csv is null) return new Page<CustomerEntry>([], watermark, true);

        var items = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1)
            .Select(line => line.Split(';'))
            .Where(c => c.Length >= 4 && c[2].Trim() == "F")
            .Select(c => (Code: c[0].Trim(), Name: Empty(c[1]), Cpf: CustomerDocuments.Cpf(c[3])))
            .Where(c => c.Code.Length > 0 && c.Name is not null && c.Cpf is not null)
            .Select(c => new CustomerEntry(c.Code, c.Cpf!, c.Name!))
            .ToList();
        return new Page<CustomerEntry>(items, null, true);
    }

    /// <summary>What the push endpoint received - drained by the pipeline.</summary>
    public Task<Page<PriceEntry>> GetPricesAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var drained = new List<PriceEntry>();
        while (_pushed.TryDequeue(out var p)) drained.Add(p);
        return Task.FromResult(new Page<PriceEntry>(drained, watermark, true));
    }

    public void Receive(IEnumerable<PriceEntry> prices)
    {
        ArgumentNullException.ThrowIfNull(prices);
        foreach (var p in prices) _pushed.Enqueue(p);
    }

    public async Task<SalePublication> PublishSaleAsync(CanonicalSale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        var csv = new StringBuilder("NUNOTA_PDV;LOJA;DATA;CAIXA;SEQ;ITEM;CODPROD;QTD;VLRUNIT;VLRDESC;VLRTOT\n");
        foreach (var l in sale.Lines)
        {
            csv.Append(CultureInfo.InvariantCulture, $"{sale.SaleId};{sale.StoreCode};{sale.BusinessDate:yyyy-MM-dd};{sale.Register};{sale.Sequence};");
            csv.Append(CultureInfo.InvariantCulture, $"{l.Number};{l.ErpCode};{l.Quantity};{l.UnitPrice};{l.Discount};{l.Net}\n");
        }

        await files.WriteAsync($"venda_{sale.SaleId:N}.csv", csv.ToString(), cancellationToken); // write-once: a resend is a no-op
        return SalePublication.Ok($"venda_{sale.SaleId:N}.csv");
    }

    private static string? Empty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
