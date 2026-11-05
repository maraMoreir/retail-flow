using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.StoreCatalog.Pricing;

/// <summary>
/// A price rule as replicated from the ERP (ADR-0009, ADR-0020): declarative, with its own
/// validity. The ERP owns the rule; the POS only resolves it - offline, at the right
/// instant, because a rule that starts at midnight already sits in the store's replica
/// before midnight.
///
/// <see cref="Store"/> null means every store of the chain; a store-specific rule is more
/// specific but, by Lei 10.962, never beats a lower valid price.
/// </summary>
public abstract record PriceRule(string Id, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo)
{
    public bool IsValidAt(DateTimeOffset at, StoreId store) =>
        at >= ValidFrom && (ValidTo is null || at < ValidTo) && (Store is null || Store == store);
}

/// <summary>The list price of a product (tabela de preço).</summary>
public sealed record ListPrice(string Id, ProductCode Product, decimal Price, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo = null)
    : PriceRule(Id, Store, ValidFrom, ValidTo);

/// <summary>A promotional unit price ("de R$ 12,90 por R$ 9,90").</summary>
public sealed record PromotionalPrice(string Id, ProductCode Product, decimal Price, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo = null)
    : PriceRule(Id, Store, ValidFrom, ValidTo);

/// <summary>A unit price from a minimum quantity on (atacarejo: "a partir de 6 unidades").</summary>
public sealed record QuantityPrice(string Id, ProductCode Product, decimal MinimumQuantity, decimal Price, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo = null)
    : PriceRule(Id, Store, ValidFrom, ValidTo);

/// <summary>
/// A basket promotion: it is not a unit price, it is a discount on a combination of units,
/// and it is the case "desconto percentual" models cannot express. Applied after unit
/// prices are resolved, in <see cref="Priority"/> order; each unit takes part in at most one.
/// </summary>
public abstract record BasketPromotion(string Id, int Priority, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo)
    : PriceRule(Id, Store, ValidFrom, ValidTo);

/// <summary>"Leve 3, pague 2": every <see cref="Buy"/> units, <see cref="Buy"/> - <see cref="Pay"/> are free.</summary>
public sealed record BuyXPayY(string Id, ProductCode Product, int Buy, int Pay, int Priority, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo = null)
    : BasketPromotion(Id, Priority, Store, ValidFrom, ValidTo);

/// <summary>A kit: these quantities of these products together cost <see cref="Price"/>.</summary>
public sealed record ComboPrice(string Id, IReadOnlyDictionary<ProductCode, int> Components, decimal Price, int Priority, StoreId? Store, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo = null)
    : BasketPromotion(Id, Priority, Store, ValidFrom, ValidTo);
