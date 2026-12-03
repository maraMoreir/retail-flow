using Microsoft.EntityFrameworkCore;
using RetailFlow.Api.Tenancy;
using RetailFlow.StoreCatalog.Persistence;

namespace RetailFlow.Api.Catalog;

internal sealed record CatalogProductRow(
    string Code, string Description, string? Gtin, string Unit, string? Ncm, bool HasTax, string Source, bool Active,
    decimal? Price, int ValidPrices, DateTimeOffset UpdatedAt);

internal sealed record CatalogPage(int Total, int Active, int Priced, int WithTax, IReadOnlyList<CatalogProductRow> Products);

/// <summary>
/// The catalog replica as operations sees it: what came from the ERP, with today's list
/// price and whether the store can sell it - a product without a tax classification is
/// held back from the stores (see <see cref="CatalogFeedEndpoint"/>). Read-only: the ERP
/// owns the catalog, the Admin only looks at it.
/// </summary>
internal static class CatalogAdminEndpoints
{
    public const int MaxTake = 200;

    public static IEndpointRouteBuilder MapCatalogAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/admin/v1").RequireAuthorization("AdminOnly").MapGet("/catalog/products", async (
            string? search, int? take, StoreCatalogDbContext db, RequestContext context, TimeProvider time, CancellationToken ct) =>
        {
            var tenant = context.Tenant.Value;
            var now = time.GetUtcNow();
            var products = db.Products.AsNoTracking().Where(p => p.TenantId == tenant);
            var prices = db.PriceRules.AsNoTracking()
                .Where(r => r.TenantId == tenant && r.Active && r.Kind == "list" && r.ValidFrom <= now && (r.ValidTo == null || r.ValidTo > now));

            var total = await products.CountAsync(ct);
            var active = await products.CountAsync(p => p.Active, ct);
            var withTax = await products.CountAsync(p => p.Active && p.Tax != null, ct);
            var priced = await products.CountAsync(p => p.Active && prices.Any(r => r.ProductCode == p.Code), ct);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var pattern = $"%{search.Trim()}%";
                products = products.Where(p => EF.Functions.ILike(p.Code, pattern) || EF.Functions.ILike(p.Description, pattern) || (p.Gtin != null && EF.Functions.ILike(p.Gtin, pattern)));
            }

            var rows = await products
                .OrderByDescending(p => p.Active).ThenBy(p => p.Description)
                .Take(Math.Clamp(take ?? 100, 1, MaxTake))
                .Select(p => new CatalogProductRow(
                    p.Code, p.Description, p.Gtin, p.Unit, p.Ncm, p.Tax != null, p.Source, p.Active,
                    // What the till charges: with two list prices valid at once, the lower
                    // (Lei 10.962/2004, PriceResolver) - not the newest.
                    prices.Where(r => r.ProductCode == p.Code).Min(r => (decimal?)r.Price),
                    prices.Count(r => r.ProductCode == p.Code),
                    p.UpdatedAt))
                .ToListAsync(ct);

            return Results.Ok(new CatalogPage(total, active, priced, withTax, rows));
        });

        return app;
    }
}
