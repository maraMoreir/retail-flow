using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Identity;

public class TransactionKeyTests
{
    private static TransactionKey Key(string register, long sequence) => TransactionKey.From(
        TenantId.From(Guid.CreateVersion7()),
        StoreId.From(Guid.CreateVersion7()),
        BusinessDate.From(new DateOnly(2026, 3, 14)),
        RegisterId.From(register),
        sequence);

    [Fact]
    public void ReadsAsSomethingAHumanCanQuote()
    {
        var store = StoreId.From(Guid.CreateVersion7());
        var key = TransactionKey.From(
            TenantId.From(Guid.CreateVersion7()), store,
            BusinessDate.From(new DateOnly(2026, 3, 14)),
            RegisterId.From("003"), 1457);

        Assert.Equal($"{store}/2026-03-14/003/1457", key.ToString());
    }

    [Fact]
    public void SequenceIsOneBased()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Key("001", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Key("001", -1));
    }

    [Fact]
    public void SameSequenceOnDifferentRegisters_AreDifferentTransactions()
    {
        // Sequences are partitioned per register, so two tills can both be on number 7
        // without any coordination between them.
        Assert.NotEqual(Key("001", 7), Key("002", 7));
    }

    [Fact]
    public void RegisterIdIsTrimmedAndRequired()
    {
        Assert.Equal("003", RegisterId.From("  003 ").Value);
        Assert.Throws<ArgumentException>(() => RegisterId.From("   "));
    }

    [Fact]
    public void IdentifiersRejectEmptyGuids()
    {
        Assert.Throws<ArgumentException>(() => TenantId.From(Guid.Empty));
        Assert.Throws<ArgumentException>(() => StoreId.From(Guid.Empty));
        Assert.Throws<ArgumentException>(() => DeviceId.From(Guid.Empty));
    }
}
