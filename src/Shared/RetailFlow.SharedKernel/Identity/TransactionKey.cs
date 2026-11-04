namespace RetailFlow.SharedKernel.Identity;

/// <summary>
/// The business identity of a POS transaction: store, business day, register and a
/// sequence local to that register. Reverse-engineered from how production retail
/// systems key their transaction log - Oracle Retail Sales Audit uses
/// <c>STORE + DAY_DT + TRAN_SEQ_NO + REGISTER_ID</c> for exactly this.
///
/// A GUID does not replace this and this does not replace a GUID. The surrogate key
/// stays as the technical identity used for idempotency and for referencing across
/// modules (docs/ADRs/ADR-0022 says reference by id, never by type). What the natural
/// key adds is the identity a tax auditor, an accountant and a cashier can all say out
/// loud without opening the database - and it turns "reprocess store 42 on 2026-03-14"
/// into a primary-key prefix scan instead of a timestamp range.
///
/// The sequence is per register, which means two registers can never collide no matter
/// which one is alive, who thinks it is the leader, or whether the store LAN split.
/// Same move as leasing fiscal number ranges per <see cref="DeviceId"/>: partition the
/// resource instead of coordinating access to it.
/// </summary>
public readonly record struct TransactionKey
{
    public TenantId Tenant { get; }

    public StoreId Store { get; }

    public BusinessDate BusinessDate { get; }

    public RegisterId Register { get; }

    public long Sequence { get; }

    private TransactionKey(TenantId tenant, StoreId store, BusinessDate businessDate,
        RegisterId register, long sequence)
    {
        Tenant = tenant;
        Store = store;
        BusinessDate = businessDate;
        Register = register;
        Sequence = sequence;
    }

    public static TransactionKey From(TenantId tenant, StoreId store, BusinessDate businessDate,
        RegisterId register, long sequence)
    {
        if (sequence <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequence), sequence,
                "Transaction sequence is 1-based and must be positive.");
        }

        return new TransactionKey(tenant, store, businessDate, register, sequence);
    }

    /// <summary>
    /// Readable on a receipt, in a support ticket and in a reconciliation report.
    /// </summary>
    public override string ToString() => $"{Store}/{BusinessDate}/{Register}/{Sequence}";
}
