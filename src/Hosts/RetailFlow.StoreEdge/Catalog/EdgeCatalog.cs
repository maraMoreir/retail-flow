using System.Collections.Concurrent;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Catalog;

internal sealed class CatalogSchema : IEdgeSchema
{
    public string Prefix => "catalog_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS catalog_products (
            code        TEXT PRIMARY KEY,
            document    TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS catalog_price_rules (
            id          TEXT PRIMARY KEY,
            document    TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS catalog_watermarks (
            feed        TEXT PRIMARY KEY,
            watermark   TEXT NOT NULL
        );
        """;
}

/// <summary>A product as the till and the NFC-e need it, with its tax classification for this store's state.</summary>
internal sealed record ReplicatedProduct(string Code, string Description, string? Gtin, string Unit, TaxClassification Tax);

/// <summary>
/// A price rule as it travels and is stored - flat, because the domain's rules are a
/// hierarchy with a ProductCode-keyed dictionary that JSON does not carry by itself.
/// </summary>
internal sealed record PriceRuleDocument(
    string Id,
    string Kind,
    Guid? Store,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    string? Product = null,
    decimal Price = 0m,
    decimal MinimumQuantity = 0m,
    int Buy = 0,
    int Pay = 0,
    int Priority = 0,
    IReadOnlyList<ComboComponent>? Components = null)
{
    public PriceRule ToRule()
    {
        var store = Store is { } s ? StoreId.From(s) : (StoreId?)null;
        return Kind switch
        {
            "list" => new ListPrice(Id, new ProductCode(Product!), Price, store, ValidFrom, ValidTo),
            "promotional" => new PromotionalPrice(Id, new ProductCode(Product!), Price, store, ValidFrom, ValidTo),
            "quantity" => new QuantityPrice(Id, new ProductCode(Product!), MinimumQuantity, Price, store, ValidFrom, ValidTo),
            "buy_x_pay_y" => new BuyXPayY(Id, new ProductCode(Product!), Buy, Pay, Priority, store, ValidFrom, ValidTo),
            "combo" => new ComboPrice(Id, (Components ?? []).ToDictionary(c => new ProductCode(c.Product), c => c.Quantity), Price, Priority, store, ValidFrom, ValidTo),
            _ => throw new InvalidOperationException($"Unknown price rule kind '{Kind}'."),
        };
    }
}

internal sealed record ComboComponent(string Product, int Quantity);

/// <summary>One delta from the cloud: what changed since the last watermark.</summary>
internal sealed record CatalogDelta(
    string Watermark,
    IReadOnlyList<ReplicatedProduct> Products,
    IReadOnlyList<PriceRuleDocument> PriceRules,
    IReadOnlyList<string> RemovedPriceRules);

/// <summary>
/// C4 "Catalog &amp; Price Replica" (SQLite + memory). Never the source of truth - the ERP
/// is - but what the store sells from when the link is down. Rules with a future validity
/// arrive before they apply and are resolved by <see cref="PriceResolver"/> at the right
/// instant, online or not (ADR-0009).
///
/// The memory copy is rebuilt from SQLite at startup, so a reboot without the link still
/// sells at the right prices.
/// </summary>
internal sealed class EdgeCatalog(LocalDatabase database)
{
    public const string Feed = "catalog";

    private readonly ConcurrentDictionary<string, ReplicatedProduct> _products = new();
    private readonly ConcurrentDictionary<string, PriceRule> _rules = new();

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using (var products = connection.CreateCommand())
        {
            products.CommandText = "SELECT document FROM catalog_products";
            await using var reader = await products.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var p = EdgeJson.Read<ReplicatedProduct>(reader.GetString(0));
                _products[p.Code] = p;
            }
        }

        await using var rules = connection.CreateCommand();
        rules.CommandText = "SELECT document FROM catalog_price_rules";
        await using var rulesReader = await rules.ExecuteReaderAsync(cancellationToken);
        while (await rulesReader.ReadAsync(cancellationToken))
        {
            var r = EdgeJson.Read<PriceRuleDocument>(rulesReader.GetString(0));
            _rules[r.Id] = r.ToRule();
        }
    }

    public async Task<string?> WatermarkAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT watermark FROM catalog_watermarks WHERE feed = $feed";
        command.Parameters.AddWithValue("$feed", Feed);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>Applies a delta and its watermark in one transaction: a delta is either in or not.</summary>
    public async Task ApplyAsync(CatalogDelta delta, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delta);
        var rules = delta.PriceRules.Select(d => (Doc: d, Rule: d.ToRule())).ToList(); // validate before writing

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var tx = connection.BeginTransaction();
        foreach (var product in delta.Products)
        {
            await ExecAsync(connection, tx, "INSERT INTO catalog_products (code, document) VALUES ($k, $d) ON CONFLICT (code) DO UPDATE SET document = $d",
                product.Code, EdgeJson.Write(product), cancellationToken);
        }

        foreach (var (doc, _) in rules)
        {
            await ExecAsync(connection, tx, "INSERT INTO catalog_price_rules (id, document) VALUES ($k, $d) ON CONFLICT (id) DO UPDATE SET document = $d",
                doc.Id, EdgeJson.Write(doc), cancellationToken);
        }

        foreach (var removed in delta.RemovedPriceRules)
        {
            await ExecAsync(connection, tx, "DELETE FROM catalog_price_rules WHERE id = $k", removed, null, cancellationToken);
        }

        await ExecAsync(connection, tx, "INSERT INTO catalog_watermarks (feed, watermark) VALUES ($k, $d) ON CONFLICT (feed) DO UPDATE SET watermark = $d",
            Feed, delta.Watermark, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        foreach (var product in delta.Products) _products[product.Code] = product;
        foreach (var (doc, rule) in rules) _rules[doc.Id] = rule;
        foreach (var removed in delta.RemovedPriceRules) _rules.TryRemove(removed, out _);
    }

    public ReplicatedProduct? Product(string code) => _products.TryGetValue(code, out var p) ? p : null;

    /// <summary>
    /// What the till typed or scanned: an exact GTIN or code answers alone (a scanner reads
    /// one product, never a list); anything else is a search by name, words in any order.
    /// </summary>
    public IReadOnlyList<ReplicatedProduct> Find(string query, int limit)
    {
        var text = query.Trim();
        if (text.Length == 0) return [];

        var exact = _products.Values
            .Where(p => string.Equals(p.Gtin, text, StringComparison.Ordinal) || string.Equals(p.Code, text, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count > 0) return exact;

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return
        [
            .. _products.Values
                .Where(p => words.All(w => p.Description.Contains(w, StringComparison.OrdinalIgnoreCase) || p.Code.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p.Description, StringComparer.Ordinal)
                .Take(limit),
        ];
    }

    public PricingResult Price(IReadOnlyList<CartLine> cart, StoreId store, DateTimeOffset at, Currency currency) =>
        PriceResolver.Resolve(cart, [.. _rules.Values], store, at, currency);

    private static async Task ExecAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction tx, string sql, string key, string? doc, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$k", key);
        if (doc is not null) command.Parameters.AddWithValue("$d", doc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
