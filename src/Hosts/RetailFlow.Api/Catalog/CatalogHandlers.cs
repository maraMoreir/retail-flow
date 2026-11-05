using System.Globalization;
using System.Text.Json;
using RetailFlow.Contracts.Catalog;
using RetailFlow.StoreCatalog.Persistence;

namespace RetailFlow.Api.Catalog;

/// <summary>
/// The catalog replica's door from the ERP Connector (C4: ErpIntegration "escreve
/// catálogo, preço e estoque" - by event, never by reaching into this schema). Upserts,
/// so a redelivered event changes nothing.
///
/// The DbContext is resolved from the message's scope, not taken as a parameter. A
/// DbContext parameter makes Wolverine wrap the handler in its EF transaction middleware,
/// and with a context registered through AddDbContext its code generation cannot compose
/// the two ("Frame chain is being re-arranged") - and a handler Wolverine cannot build
/// drops every message: consumed, no dead letter, no row. The feed test found it. These
/// handlers need no wrapping transaction: every statement is an idempotent upsert.
/// </summary>
public static class CatalogChangedHandler
{
    public static Task Handle(CatalogChangedV1 change, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return new CatalogReplica(services.GetRequiredService<StoreCatalogDbContext>(), services.GetRequiredService<TimeProvider>())
            .ApplyAsync(change, cancellationToken);
    }
}

public static class CatalogSnapshotCompletedHandler
{
    public static Task Handle(CatalogSnapshotCompletedV1 snapshot, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return new CatalogReplica(services.GetRequiredService<StoreCatalogDbContext>(), services.GetRequiredService<TimeProvider>())
            .CompleteSnapshotAsync(snapshot, cancellationToken);
    }
}

/// <summary>
/// GET /edge/v1/catalog?since=N: what changed in the replica since the store's watermark,
/// in the shape the Store Edge's replica applies. Products without a tax classification
/// are held back - a store cannot issue an NFC-e for them, so selling them would fail at
/// the till instead of here.
/// </summary>
internal static class CatalogFeedEndpoint
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> GetAsync(string? since, CatalogReplica replica, Tenancy.RequestContext context, CancellationToken ct)
    {
        var from = long.TryParse(since, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0L;
        var feed = await replica.SinceAsync(context.Tenant.Value, from, cancellationToken: ct);
        if (feed.Watermark == from) return Results.NoContent();

        var products = feed.Products
            .Where(p => p.Active && p.Tax is not null)
            .Select(p =>
            {
                var tax = JsonSerializer.Deserialize<CatalogChangedV1.Tax>(p.Tax!, Web)!;
                return new
                {
                    code = p.Code,
                    description = p.Description,
                    gtin = p.Gtin,
                    unit = p.Unit,
                    tax = new
                    {
                        ncm = p.Ncm ?? string.Empty,
                        cest = p.Cest,
                        origin = tax.Origin,
                        cfop = tax.Cfop,
                        icms = tax.Icms,
                        icmsRate = tax.IcmsRate,
                        fcpRate = tax.FcpRate,
                        icmsBaseReduction = tax.IcmsBaseReduction,
                        pisCofins = tax.PisCofins,
                    },
                };
            });

        var rules = feed.Rules.Where(r => r.Active).Select(r => new
        {
            id = r.Id,
            kind = r.Kind,
            store = (Guid?)null,
            validFrom = r.ValidFrom,
            validTo = r.ValidTo,
            product = r.ProductCode,
            price = r.Price,
        });

        return Results.Json(new
        {
            watermark = feed.Watermark.ToString(CultureInfo.InvariantCulture),
            products,
            priceRules = rules,
            removedPriceRules = feed.Rules.Where(r => !r.Active).Select(r => r.Id),
        }, Web);
    }
}
