namespace RetailFlow.SharedKernel.Identity;

/// <summary>
/// The retail chain. Dormant by design: today there is exactly one, resolved from
/// configuration rather than from a token - see docs/ADRs/ADR-0014-tenantid-dormente.md.
/// It exists now because the expensive half of multi-tenancy is not the mechanism,
/// it is the column: adding one to hundreds of millions of rows and then auditing
/// every query that must filter by it.
/// </summary>
public readonly record struct TenantId(Guid Value)
{
    public static TenantId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("TenantId cannot be empty.", nameof(value))
        : new TenantId(value);

    public override string ToString() => Value.ToString();
}

/// <summary>
/// A physical location. The partition key of practically everything: sales, fiscal
/// documents, cash sessions and stock movements all belong to one.
/// </summary>
public readonly record struct StoreId(Guid Value)
{
    public static StoreId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("StoreId cannot be empty.", nameof(value))
        : new StoreId(value);

    public override string ToString() => Value.ToString();
}

/// <summary>
/// One installation of RetailFlow software: today a Store Edge, tomorrow possibly a
/// register emitting on its own. Identity belongs to the <em>device</em>, not to the
/// store, so that revoking a stolen machine does not take the store down with it -
/// see docs/ADRs/ADR-0026-identidade-do-edge.md.
///
/// This is also the unit a fiscal number range is leased to
/// (docs/ADRs/ADR-0006-fiscal-contexto-isolado.md), which is what makes
/// coordination-free emission possible.
/// </summary>
public readonly record struct DeviceId(Guid Value)
{
    public static DeviceId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("DeviceId cannot be empty.", nameof(value))
        : new DeviceId(value);

    public override string ToString() => Value.ToString();
}

/// <summary>
/// A till. Part of the natural key of a transaction (see <see cref="TransactionKey"/>)
/// and the unit a transaction sequence is partitioned by - the same
/// partition-instead-of-coordinate move as <see cref="DeviceId"/> for fiscal numbers.
/// </summary>
public readonly record struct RegisterId(string Value)
{
    public static RegisterId From(string value) => string.IsNullOrWhiteSpace(value)
        ? throw new ArgumentException("RegisterId cannot be blank.", nameof(value))
        : new RegisterId(value.Trim());

    public override string ToString() => Value;
}
