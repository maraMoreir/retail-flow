using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Api.Tenancy;
using RetailFlow.StoreCatalog.Persistence;

namespace RetailFlow.Api.Catalog;

internal sealed record CatalogProductRow(
    string Code, string Description, string? Gtin, string Unit, string? Ncm, bool HasTax, string Source, bool Active,
    decimal? Price, int ValidPrices, DateTimeOffset UpdatedAt);

/// <summary>
/// One page of the catalog. <c>Total</c>, <c>Active</c>, <c>Priced</c> and <c>WithTax</c>
/// describe the whole catalog; <c>Matching</c> counts what the filters let through, and
/// <c>Products</c> is the requested page of it.
/// </summary>
internal sealed record CatalogPage(
    int Total, int Active, int Priced, int WithTax, int Matching, int Page, int PageSize, IReadOnlyList<CatalogProductRow> Products);

/// <summary>How the Admin reads a product's situation; the filter and the tag use the same four.</summary>
internal static class CatalogSituation
{
    public const string Sellable = "sellable";
    public const string NoTax = "no-tax";
    public const string NoPrice = "no-price";
    public const string Removed = "removed";
}

/// <summary>Column filters and paging, all optional, from the query string.</summary>
internal sealed record CatalogQuery(
    string? Product, string? Gtin, string? Unit, string? Ncm, decimal? PriceMin, decimal? PriceMax, string? Situation,
    int? Page, int? PageSize);

/// <summary>
/// The catalog replica as operations sees it: what came from the ERP, with today's list
/// price and whether the store can sell it - a product without a tax classification is
/// held back from the stores (see <see cref="CatalogFeedEndpoint"/>). Read-only: the ERP
/// owns the catalog, the Admin only looks at it. Filtered and paged here, in the database:
/// the Admin never receives more than one page.
/// </summary>
internal static class CatalogAdminEndpoints
{
    public const int DefaultPageSize = 15;
    public const int MaxPageSize = 100;

    public static IEndpointRouteBuilder MapCatalogAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/admin/v1").RequireAuthorization("AdminOnly").MapGet("/catalog/products", async Task<Results<Ok<CatalogPage>, ProblemHttpResult>> (
            [AsParameters] CatalogQuery query, StoreCatalogDbContext db, RequestContext context, TimeProvider time, CancellationToken ct) =>
        {
            if (query.Situation is { Length: > 0 } s && s is not (CatalogSituation.Sellable or CatalogSituation.NoTax or CatalogSituation.NoPrice or CatalogSituation.Removed))
            {
                return TypedResults.Problem(statusCode: 400, title: "catalog.situation_unknown",
                    detail: $"Situation must be {CatalogSituation.Sellable}, {CatalogSituation.NoTax}, {CatalogSituation.NoPrice} or {CatalogSituation.Removed}.");
            }

            var tenant = context.Tenant.Value;
            var now = time.GetUtcNow();
            var all = db.Products.AsNoTracking().Where(p => p.TenantId == tenant);
            var prices = db.PriceRules.AsNoTracking()
                .Where(r => r.TenantId == tenant && r.Active && r.Kind == "list" && r.ValidFrom <= now && (r.ValidTo == null || r.ValidTo > now));

            var total = await all.CountAsync(ct);
            var active = await all.CountAsync(p => p.Active, ct);
            var withTax = await all.CountAsync(p => p.Active && p.Tax != null, ct);
            var priced = await all.CountAsync(p => p.Active && prices.Any(r => r.ProductCode == p.Code), ct);

            var filtered = Filter(all, prices, query);
            var matching = await filtered.CountAsync(ct);
            var pageSize = Math.Clamp(query.PageSize ?? DefaultPageSize, 1, MaxPageSize);
            var lastPage = Math.Max(1, (int)Math.Ceiling(matching / (double)pageSize));
            var page = Math.Clamp(query.Page ?? 1, 1, lastPage);

            var rows = await filtered
                .OrderByDescending(p => p.Active).ThenBy(p => p.Description).ThenBy(p => p.Code)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => new CatalogProductRow(
                    p.Code, p.Description, p.Gtin, p.Unit, p.Ncm, p.Tax != null, p.Source, p.Active,
                    // What the till charges: with two list prices valid at once, the lower
                    // (Lei 10.962/2004, PriceResolver) - not the newest.
                    prices.Where(r => r.ProductCode == p.Code).Min(r => (decimal?)r.Price),
                    prices.Count(r => r.ProductCode == p.Code),
                    p.UpdatedAt))
                .ToListAsync(ct);

            return TypedResults.Ok(new CatalogPage(total, active, priced, withTax, matching, page, pageSize, rows));
        });

        return app;
    }

    private static IQueryable<ReplicaProduct> Filter(IQueryable<ReplicaProduct> products, IQueryable<ReplicaPriceRule> prices, CatalogQuery q)
    {
        if (Like(q.Product) is { } product)
        {
            products = products.Where(p => EF.Functions.ILike(p.Code, product, Escape) || EF.Functions.ILike(p.Description, product, Escape));
        }

        if (Like(q.Gtin) is { } gtin) products = products.Where(p => p.Gtin != null && EF.Functions.ILike(p.Gtin, gtin, Escape));
        if (Like(q.Unit) is { } unit) products = products.Where(p => EF.Functions.ILike(p.Unit, unit, Escape));
        if (Like(q.Ncm) is { } ncm) products = products.Where(p => p.Ncm != null && EF.Functions.ILike(p.Ncm, ncm, Escape));

        if (q.PriceMin is { } min)
        {
            products = products.Where(p => prices.Where(r => r.ProductCode == p.Code).Min(r => (decimal?)r.Price) >= min);
        }

        if (q.PriceMax is { } max)
        {
            products = products.Where(p => prices.Where(r => r.ProductCode == p.Code).Min(r => (decimal?)r.Price) <= max);
        }

        return q.Situation switch
        {
            CatalogSituation.Removed => products.Where(p => !p.Active),
            CatalogSituation.NoTax => products.Where(p => p.Active && p.Tax == null),
            CatalogSituation.NoPrice => products.Where(p => p.Active && p.Tax != null && !prices.Any(r => r.ProductCode == p.Code)),
            CatalogSituation.Sellable => products.Where(p => p.Active && p.Tax != null && prices.Any(r => r.ProductCode == p.Code)),
            _ => products,
        };
    }

    /// <summary>A contains-pattern for ILIKE, with the user's own % and _ taken literally.</summary>
    private const string Escape = @"\";

    private static string? Like(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? null
            : "%" + text.Trim().Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%";
}
