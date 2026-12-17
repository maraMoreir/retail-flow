namespace RetailFlow.Api.Tenancy;

/// <summary>The tables of this host that carry <c>tenant_id</c>, each under row-level security (ADR-0014).</summary>
internal static class TenantTables
{
    public static readonly string[] All =
    [
        "cashier.closing_counts", "cashier.movements", "cashier.sessions",
        "customers.access_log", "customers.customers", "customers.erasures",
        "device_management.devices", "device_management.enrollment_tokens", "device_management.owed_reversals",
        "payments.transactions",
        "returns.return_items", "returns.return_refunds", "returns.returns",
        "sales.cancelled_receipts", "sales.day_audits", "sales.sale_items", "sales.sales",
        "shared.idempotency_keys", "shared.operator_pins", "shared.stores",
        "stock_ledger.movements",
        "store_catalog.price_rules", "store_catalog.products",
    ];
}
